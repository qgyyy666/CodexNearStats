using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DesktopMonitor
{
    internal sealed class RolloutName
    {
        internal string Path, Id;
        internal bool Archived, Compressed;
        internal DateTime? Created;
    }

    internal struct ReadFileStamp
    {
        internal uint Volume;
        internal ulong Index;
        internal long Created, Written, Length;

        internal bool SameFile(ReadFileStamp other)
        {
            return Volume == other.Volume && Index == other.Index && Created == other.Created;
        }
    }

    // Builds the allowlist from local drive paths. Every opened handle is checked before reading.
    internal static class ReadOnlyFiles
    {
        private const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
        private static readonly StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
        private const string Uuid = @"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}";
        private static readonly Regex FileName = new Regex(
            @"\Arollout-(?<start>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}-[0-9]{2}-[0-9]{2})-(?<id>" +
            Uuid + @")(?:_" + Uuid + @")?\.jsonl(?<compressed>\.zst)?\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        [StructLayout(LayoutKind.Sequential)]
        private struct TimePair { internal uint Low, High; }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleInfo
        {
            internal uint Attributes;
            internal TimePair Creation, Access, Write;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder name, uint capacity, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetFileType(SafeFileHandle handle);

        internal static string LocalPath(string candidate)
        {
            if (String.IsNullOrWhiteSpace(candidate) || candidate.Length < 3 ||
                !((candidate[0] >= 'A' && candidate[0] <= 'Z') || (candidate[0] >= 'a' && candidate[0] <= 'z')) ||
                candidate[1] != ':' || (candidate[2] != '\\' && candidate[2] != '/') ||
                candidate.IndexOf(':', 2) >= 0 || candidate.IndexOf('\0') >= 0)
                throw new IOException("需要本地驱动器上的普通路径。");
            string full = Path.GetFullPath(candidate.Replace('/', '\\'));
            string root = Path.GetPathRoot(full);
            if (root == null || root.Length != 3) throw new IOException("无法核验本地路径。");
            return full.Length == root.Length ? root : full.TrimEnd('\\');
        }

        private static void CheckChain(string path, bool directory)
        {
            string root = Path.GetPathRoot(path);
            DriveType type = new DriveInfo(root).DriveType;
            if (type == DriveType.Network || type == DriveType.Unknown || type == DriveType.NoRootDirectory)
                throw new IOException("只允许读取本地普通文件。");
            var segments = new Stack<string>();
            for (string p = path; p != null; p = Path.GetDirectoryName(p))
            {
                segments.Push(p);
                if (String.Equals(p, root, IgnoreCase)) break;
            }
            while (segments.Count > 0)
            {
                string current = segments.Pop();
                bool leaf = segments.Count == 0;
                FileAttributes a = File.GetAttributes(current);
                bool isDirectory = (a & FileAttributes.Directory) != 0;
                if ((a & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    (leaf ? isDirectory != directory : !isDirectory))
                    throw new IOException("路径包含重解析点或非普通文件。");
            }
        }

        internal static bool IsDirectory(string path)
        {
            try { CheckChain(LocalPath(path), true); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
        }

        private static FileStream OpenChecked(string path)
        {
            CheckChain(path, false);
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, Sharing, 4096, FileOptions.SequentialScan);
            try
            {
                SafeFileHandle handle = file.SafeFileHandle;
                if (GetFileType(handle) != 1) throw new IOException("需要普通磁盘文件。");
                var name = new StringBuilder(512);
                uint size = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
                if (size >= name.Capacity)
                {
                    if (size > 32768) throw new IOException("路径长度超出可核验范围。");
                    name = new StringBuilder((int)size + 1);
                    size = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
                }
                if (size == 0 || size >= name.Capacity) throw new IOException("无法核验已打开文件的路径。");
                string resolved = name.ToString();
                if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved.Substring(4);
                if (!String.Equals(resolved, path, IgnoreCase))
                    throw new IOException("文件路径已重定向。");
                HandleInfo info;
                if (!GetFileInformationByHandle(handle, out info) || info.Links != 1 ||
                    ((FileAttributes)info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw new IOException("文件属性不符合普通文件要求。");
                return file;
            }
            catch { file.Dispose(); throw; }
        }

        internal static ReadFileStamp Stamp(FileStream file)
        {
            HandleInfo info;
            if (!GetFileInformationByHandle(file.SafeFileHandle, out info))
                throw new IOException("无法核验文件标识。", new Win32Exception(Marshal.GetLastWin32Error()));
            return new ReadFileStamp {
                Volume = info.Volume, Index = ((ulong)info.IndexHigh << 32) | info.IndexLow,
                Created = (long)(((ulong)info.Creation.High << 32) | info.Creation.Low),
                Written = (long)(((ulong)info.Write.High << 32) | info.Write.Low),
                Length = (long)(((ulong)info.SizeHigh << 32) | info.SizeLow)
            };
        }

        internal static FileStream OpenModelCache(string codexHome)
        {
            return OpenChecked(Path.Combine(LocalPath(codexHome), "models_cache.json"));
        }

        internal static FileStream OpenIndex(string home)
        {
            return OpenChecked(Path.Combine(LocalPath(home), "session_index.jsonl"));
        }

        internal static FileStream OpenRollout(string home, string path)
        {
            RolloutName parsed;
            if (!TryRollout(home, path, out parsed)) throw new IOException("文件位于会话索引范围以外。");
            return OpenChecked(parsed.Path);
        }

        internal static bool TryRollout(string home, string path, out RolloutName result)
        {
            result = null;
            string full;
            try { full = LocalPath(path); }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            string prefix = home.TrimEnd('\\') + "\\";
            if (!full.StartsWith(prefix, IgnoreCase)) return false;
            string[] parts = full.Substring(prefix.Length).Split('\\');
            bool archived = parts.Length == 2 && String.Equals(parts[0], "archived_sessions", IgnoreCase);
            DateTime date;
            if (!archived && (parts.Length != 5 || !String.Equals(parts[0], "sessions", IgnoreCase) ||
                !DateTime.TryParseExact(parts[1] + "/" + parts[2] + "/" + parts[3], "yyyy/MM/dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out date))) return false;
            string leaf = parts[parts.Length - 1];
            Match match = FileName.Match(leaf);
            if (!match.Success || !DateTime.TryParseExact(match.Groups["start"].Value, "yyyy-MM-dd'T'HH-mm-ss",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out date)) return false;
            result = new RolloutName { Path = full, Id = match.Groups["id"].Value.ToLowerInvariant(), Archived = archived,
                Compressed = match.Groups["compressed"].Success, Created = date };
            return true;
        }

        internal static FileInfo Metadata(string path)
        {
            CheckChain(path, false);
            var info = new FileInfo(path);
            info.Refresh();
            return info;
        }

        private static IEnumerable<string> Directories(string path, Action failed)
        {
            IEnumerator<string> it = null;
            try
            {
                CheckChain(path, true);
                it = Directory.EnumerateDirectories(path, "*").GetEnumerator();
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
            catch (IOException) { failed(); }
            catch (UnauthorizedAccessException) { failed(); }
            if (it == null) yield break;
            using (it)
            {
                while (true)
                {
                    bool ok;
                    try { ok = it.MoveNext(); }
                    catch (DirectoryNotFoundException) { ok = false; }
                    catch (IOException) { failed(); ok = false; }
                    catch (UnauthorizedAccessException) { failed(); ok = false; }
                    if (!ok) yield break;
                    yield return it.Current;
                }
            }
        }

        private static bool Digits(string path, int length)
        {
            string name = Path.GetFileName(path);
            if (name.Length != length) return false;
            for (int i = 0; i < name.Length; i++) if (name[i] < '0' || name[i] > '9') return false;
            return true;
        }

        private static IEnumerable<FileInfo> RolloutsIn(string directory, Action failed)
        {
            IEnumerator<FileInfo> it = null;
            try
            {
                CheckChain(directory, true);
                it = new DirectoryInfo(directory).EnumerateFiles("rollout-*.jsonl*").GetEnumerator();
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
            catch (IOException) { failed(); }
            catch (UnauthorizedAccessException) { failed(); }
            if (it == null) yield break;
            using (it)
            {
                while (true)
                {
                    bool ok;
                    try { ok = it.MoveNext(); }
                    catch (DirectoryNotFoundException) { ok = false; }
                    catch (IOException) { failed(); ok = false; }
                    catch (UnauthorizedAccessException) { failed(); ok = false; }
                    if (!ok) yield break;
                    FileInfo info = it.Current;
                    FileAttributes blocked = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory;
                    bool safe;
                    try { safe = (info.Attributes & blocked) == 0; }
                    catch (FileNotFoundException) { safe = false; }
                    catch (DirectoryNotFoundException) { safe = false; }
                    catch (IOException) { failed(); safe = false; }
                    catch (UnauthorizedAccessException) { failed(); safe = false; }
                    if (safe) yield return info;
                    else yield return null;
                }
            }
        }

        // Directory enumeration supplies populated attributes, length and write time in the
        // same OS call. Opening contents still repeats the full path and handle validation.
        // Null yields also budget directory visits when walking mostly empty trees.
        internal static IEnumerable<FileInfo> WalkMetadata(string home, Action failed)
        {
            string live = Path.Combine(home, "sessions");
            string today = Path.Combine(live, DateTime.Today.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture).Replace('/', '\\'));
            string yesterday = Path.Combine(live, DateTime.Today.AddDays(-1).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture).Replace('/', '\\'));
            foreach (string day in new string[] { today, yesterday })
                foreach (FileInfo file in RolloutsIn(day, failed)) yield return file;
            foreach (string year in Directories(live, failed))
            {
                yield return null;
                if (!Digits(year, 4)) continue;
                foreach (string month in Directories(year, failed))
                {
                    yield return null;
                    if (!Digits(month, 2)) continue;
                    foreach (string day in Directories(month, failed))
                    {
                        yield return null;
                        if (!Digits(day, 2) || String.Equals(day, today, IgnoreCase) || String.Equals(day, yesterday, IgnoreCase)) continue;
                        foreach (FileInfo file in RolloutsIn(day, failed)) yield return file;
                    }
                }
            }
            foreach (FileInfo file in RolloutsIn(Path.Combine(home, "archived_sessions"), failed)) yield return file;
        }

        internal static IEnumerable<string> Walk(string home, Action failed)
        {
            foreach (FileInfo info in WalkMetadata(home, failed)) yield return info == null ? null : info.FullName;
        }
    }

    // A historical page reads exactly the byte span committed at open time, including
    // concatenated compressed frames. An active writer cannot extend that replay.
    internal sealed class PrefixRead : Stream
    {
        private readonly Stream source;
        private long remaining;
        internal PrefixRead(Stream source, long length) { this.source = source; remaining = length; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = source.Read(buffer, offset, (int)Math.Min(remaining, count));
            if (count > 0 && remaining > 0 && n == 0) throw new IOException("日志在回放期间被截断。");
            remaining -= n; return n;
        }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
    }

    internal sealed class JsonLines : IDisposable
    {
        internal const int Limit = 1024 * 1024;
        // A supported rollout's completed-item mirror can include a multi-MiB tool result.
        // The title index keeps its smaller limit. Oversized rows are discarded up to newline.
        internal const int RolloutLimit = 4 * 1024 * 1024;
        private readonly int limit;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly Action<string> row;
        private readonly Action skipped;
        private MemoryStream carry;
        private bool discard;

        internal JsonLines(Action<string> row, Action skipped, int limit = Limit)
        { this.row = row; this.skipped = skipped; this.limit = limit; }
        internal bool Pending { get { return discard || (carry != null && carry.Length > 0); } }

        internal void Push(byte[] data, int count)
        {
            int at = 0;
            while (at < count)
            {
                int end = Array.IndexOf<byte>(data, 10, at, count - at);
                bool complete = end >= 0;
                int n = (complete ? end : count) - at;
                if (!discard && n + (carry == null ? 0L : carry.Length) > limit)
                {
                    Clear(); discard = true;
                }
                if (!discard && (carry != null || !complete))
                {
                    if (carry == null) carry = new MemoryStream();
                    carry.Write(data, at, n);
                }
                if (!complete) return;
                if (discard) skipped();
                else if (carry != null) Emit(carry.GetBuffer(), 0, (int)carry.Length);
                else Emit(data, at, n);
                Clear();
                at = end + 1;
            }
        }

        private void Emit(byte[] data, int at, int length)
        {
            if (length > 0 && data[at + length - 1] == 13) length--;
            if (length == 0) return;
            string text;
            try { text = Utf8.GetString(data, at, length); }
            catch (DecoderFallbackException) { skipped(); return; }
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            if (text.Length > 0) row(text);
        }

        private void Clear()
        {
            if (carry != null) { carry.Dispose(); carry = null; }
            discard = false;
        }

        public void Dispose() { Clear(); }
    }

    // Retains a byte offset, line fragment and small guards for in-place truncation/regrowth.
    // Plain files close after each slice. Only an in-progress compressed replay holds an input.
    internal sealed class LogFeed : IDisposable
    {
        private readonly Func<FileStream> open;
        private readonly bool compressed;
        private readonly Action reset;
        private readonly JsonLines lines;
        private readonly byte[] first = new byte[192], last = new byte[192], probe = new byte[192];
        private int firstCount, lastCount;
        private ReadFileStamp tag;
        private bool tagged;
        private Stream decoder;
        internal long Offset;
        internal bool AtEnd;
        internal bool PendingLine { get { return lines.Pending; } }
        internal ReadFileStamp? VerifiedStamp { get { return tagged ? (ReadFileStamp?)tag : null; } }

        internal LogFeed(Func<FileStream> open, bool compressed, Action<string> row, Action skipped, Action reset, int lineLimit = JsonLines.Limit)
        {
            this.open = open; this.compressed = compressed; this.reset = reset;
            lines = new JsonLines(row, skipped, lineLimit);
        }

        private void CloseDecoder()
        {
            if (decoder != null) { decoder.Dispose(); decoder = null; }
        }

        private void Reset()
        {
            CloseDecoder(); lines.Dispose();
            AtEnd = false; Offset = 0; firstCount = 0; lastCount = 0;
            reset();
        }

        private bool Match(FileStream file, long position, byte[] expected, int count)
        {
            if (count == 0) return true;
            file.Position = position;
            int have = 0;
            while (have < count)
            {
                int n = file.Read(probe, have, count - have);
                if (n == 0) return false;
                have += n;
            }
            for (int i = 0; i < count; i++) if (probe[i] != expected[i]) return false;
            return true;
        }

        private void Check(FileStream file, bool inspectGuards)
        {
            ReadFileStamp next = ReadOnlyFiles.Stamp(file);
            bool modified = tagged && (next.Length != tag.Length || next.Written != tag.Written);
            bool replaced = tagged && (!next.SameFile(tag) || next.Length < tag.Length);
            if (modified && !replaced)
            {
                replaced = compressed || next.Length == tag.Length ||
                    !Match(file, 0, first, firstCount) || !Match(file, Offset - lastCount, last, lastCount);
            }
            else if (inspectGuards && tagged && !compressed && !replaced && Offset > 0)
            {
                // Filesystems can have coarse timestamps. An explicit write notification
                // warrants checking the consumed boundaries even when all metadata matches.
                replaced = !Match(file, 0, first, firstCount) || !Match(file, Offset - lastCount, last, lastCount);
            }
            if (replaced) Reset();
            if (!tagged || modified || replaced) AtEnd = false;
            tag = next;
            tagged = true;
        }

        private void SaveGuards(byte[] data, int count)
        {
            int added = Math.Min(count, first.Length - firstCount);
            Array.Copy(data, 0, first, firstCount, added);
            firstCount += added;
            int tail = Math.Min(last.Length, count);
            if (tail < last.Length && lastCount > 0)
            {
                int keep = Math.Min(lastCount, last.Length - tail);
                Buffer.BlockCopy(last, lastCount - keep, last, 0, keep);
                Array.Copy(data, count - tail, last, keep, tail);
                lastCount = keep + tail;
            }
            else { Array.Copy(data, count - tail, last, 0, tail); lastCount = tail; }
        }

        internal int Step(byte[] buffer, bool verify, bool inspectGuards = false)
        {
            if (!compressed)
            {
                using (FileStream file = open())
                {
                    Check(file, inspectGuards);
                    if (AtEnd) return 0;
                    file.Position = Offset;
                    int n = file.Read(buffer, 0, buffer.Length);
                    if (n > 0) { lines.Push(buffer, n); SaveGuards(buffer, n); Offset += n; }
                    AtEnd = Offset >= tag.Length || n == 0;
                    return n;
                }
            }

            if (verify || decoder == null)
            {
                FileStream raw = open();
                try
                {
                    Check(raw, false);
                    if (AtEnd) return 0;
                    if (decoder == null)
                    {
                        raw.Position = 0;
                        decoder = ZstdArchive.Open(raw, false);
                        raw = null; // The decoder now owns the validated input.
                    }
                }
                finally { if (raw != null) raw.Dispose(); }
            }
            int decoded = decoder.Read(buffer, 0, buffer.Length);
            if (decoded == 0) { CloseDecoder(); AtEnd = true; }
            else { lines.Push(buffer, decoded); Offset += decoded; }
            return decoded;
        }

        public void Dispose() { CloseDecoder(); lines.Dispose(); }
    }
}
