using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DesktopMonitor.Nearby
{
    internal sealed class LedgerSegment
    {
        internal string Path;
        internal Guid Session;
        internal DateTime PrefixUtc;
        internal int Instance, Index;
    }

    internal sealed class LedgerTail
    {
        private const ulong HashStart = 14695981039346656037UL;
        private const long LargestSegment = 16 * 1024 * 1024;
        private static readonly Regex Name = new Regex(
            @"\Acodex-desktop-([a-fA-F0-9]{8}(?:-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12})-([1-9][0-9]{0,9})-t0-i([1-9][0-9]{0,8})-([0-9]{6})-([0-9]{1,2})\.log\z", RegexOptions.CultureInvariant);

        private sealed class Cursor
        {
            internal LedgerFileStamp Stamp;
            internal long Offset;
            internal ulong Checksum = HashStart;
            internal byte[] Boundary;
            internal bool Opened;
            // These requirements survive a cold replay. A shorter or different good prefix
            // and a missing formerly sealed segment can never restore positive evidence.
            internal long GoodEnd, SealedLength = -1;
            internal ulong GoodChecksum = HashStart;
            internal int BadKind;
            internal DateTime? BadStamp;
            internal Guid BadId;
            internal bool? BadActive;
            internal LedgerFileStamp? Rejected;
        }

        private readonly int pid;
        private readonly DateTime born;
        private readonly Guid? expectedSession;
        private readonly LedgerRole role;
        private readonly Dictionary<string, Cursor> cursors = new Dictionary<string, Cursor>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string permanentFailure;
        private bool knownLoss;
        private string partialLineOwner;
        internal LedgerRecords Records { get; private set; }
        internal string Failure { get { return permanentFailure; } }
        internal Guid Session { get; private set; }
        internal int FilesRead { get { return cursors.Count; } }
        internal int Rotations { get { return Math.Max(0, FilesRead - 1); } }

        internal LedgerTail(int pid, DateTime born, LedgerRole role, Guid? expectedSession)
        {
            this.pid = pid; this.born = born; this.expectedSession = expectedSession; this.role = role;
            Records = new LedgerRecords(role);
        }

        private void Lost(string status)
        {
            permanentFailure = status;
            throw new LedgerIssue(status);
        }

        private List<LedgerSegment> Plan(string root, DateTime now)
        {
            if (now < born || (now.Date - born.Date).TotalDays >= 15) throw new LedgerIssue("history-outside-retention");
            var all = new List<LedgerSegment>();
            Guid? anchor = null;
            DateTime firstAllowed = new DateTime(born.Ticks - born.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            DateTime anchorEnd = born.AddMinutes(1);
            for (DateTime day = born.Date; day <= now.Date; day = day.AddDays(1))
            {
                int enumerated = 0;
                foreach (string path in LedgerSource.ForDay(root, day, pid))
                {
                    if (++enumerated > 512) throw new LedgerIssue("coverage-limit");
                    Match m = Name.Match(Path.GetFileName(path));
                    Guid session; DateTime prefix; int writer, instance, index;
                    if (!m.Success || !Guid.TryParseExact(m.Groups[1].Value, "D", out session) || session == Guid.Empty ||
                        !Int32.TryParse(m.Groups[2].Value, out writer) || writer != pid ||
                        !Int32.TryParse(m.Groups[3].Value, out instance) || !Int32.TryParse(m.Groups[5].Value, out index) ||
                        !DateTime.TryParseExact(day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + m.Groups[4].Value,
                            "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out prefix))
                        throw new LedgerIssue("filename-schema-unknown");
                    if (prefix < firstAllowed || (expectedSession.HasValue && expectedSession.Value != session)) continue;
                    if (prefix > now.AddSeconds(2)) throw new LedgerIssue("clock-unverified");
                    all.Add(new LedgerSegment { Path = path, Session = session, PrefixUtc = prefix, Instance = instance, Index = index });
                    if (instance == 1 && prefix <= anchorEnd)
                    {
                        if (anchor.HasValue && anchor.Value != session) Lost("ambiguous-process-generation");
                        anchor = session;
                    }
                }
            }
            if (!anchor.HasValue)
            {
                if (required.Count != 0) Lost("log-segment-removed");
                throw new LedgerIssue("missing-generation-start");
            }
            if (Session != Guid.Empty && Session != anchor.Value) Lost("ambiguous-process-generation");
            Session = anchor.Value;
            all.RemoveAll(delegate(LedgerSegment s) { return s.Session != Session; });
            all.Sort(delegate(LedgerSegment left, LedgerSegment right) {
                int byTime = left.PrefixUtc.CompareTo(right.PrefixUtc);
                return byTime == 0 ? left.Index.CompareTo(right.Index) : byTime;
            });
            if (all.Count == 0 || all[0].PrefixUtc.Date != born.Date) throw new LedgerIssue("missing-generation-start");
            DateTime group = DateTime.MinValue;
            int next = 0;
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Remember even the high segment that exposed a gap, before checking continuity.
            // Its disappearance later cannot make the remaining lower segments look complete.
            foreach (LedgerSegment segment in all)
            {
                found.Add(segment.Path);
                if (segment.Instance != 1) { knownLoss = true; Lost("unknown-logger-instance"); }
                if (segment.Index >= 4) { knownLoss = true; Lost("ring-history-unverified"); }
                if (required.Add(segment.Path) && required.Count > 60) { knownLoss = true; Lost("coverage-limit"); }
            }
            foreach (LedgerSegment segment in all)
            {
                if (segment.PrefixUtc != group)
                {
                    if (group != DateTime.MinValue && (segment.PrefixUtc.Date - group.Date).TotalDays != 1)
                        Lost("log-history-gap");
                    group = segment.PrefixUtc; next = 0;
                }
                if (segment.Index != next++) Lost("log-segment-gap");
            }
            if (!required.IsSubsetOf(found)) Lost("log-segment-removed");
            if (group.Date != now.Date) throw new LedgerIssue("current-day-log-unavailable");
            return all;
        }

        private static void AddChecksum(ref ulong value, byte[] buffer, int start, int end)
        {
            unchecked { for (int i = start; i < end; i++) { value ^= buffer[i]; value *= 1099511628211UL; } }
        }

        private static byte[] Boundary(FileStream file, long offset)
        {
            int length = (int)Math.Min(128L, offset);
            byte[] sample = new byte[length];
            file.Position = offset - length;
            try
            {
                int received = 0;
                while (received < sample.Length)
                {
                    int n = file.Read(sample, received, sample.Length - received);
                    if (n == 0) throw new LedgerIssue("log-changed-during-read");
                    received += n;
                }
                using (var hash = SHA256.Create()) return hash.ComputeHash(sample);
            }
            finally { Array.Clear(sample, 0, sample.Length); }
        }

        private static bool Matches(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static bool MatchesConsumedBytes(FileStream file, Cursor cursor, byte[] scratch)
        {
            ulong checksum = HashStart;
            long left = cursor.Offset;
            file.Position = 0;
            while (left > 0)
            {
                int n = file.Read(scratch, 0, (int)Math.Min(scratch.Length, left));
                if (n <= 0) return false;
                AddChecksum(ref checksum, scratch, 0, n); left -= n;
            }
            return cursor.Checksum == checksum;
        }

        private bool RepairedRow(FileStream file, Cursor c, byte[] scratch, DateTime now)
        {
            // Every valid named row is shorter than 512 bytes. Check the same row and
            // timestamp before permitting a full replay, even when the file keeps growing.
            file.Position = c.GoodEnd;
            int n = 0;
            while (n < 512)
            {
                int read = file.Read(scratch, n, 512 - n);
                if (read == 0) return false;
                int nl = Array.IndexOf(scratch, (byte)10, n, read);
                if (nl >= 0)
                {
                    var row = Records.ProbeNext();
                    row.RequireNext(c.BadKind, c.BadStamp, c.BadId, c.BadActive);
                    row.Feed(scratch, nl + 1, born, now);
                    return row.Failure == null && row.Count == 1;
                }
                n += read;
            }
            return false;
        }

        internal bool CanReplay(string root, DateTime now, byte[] scratch)
        {
            if (knownLoss) return false;
            foreach (LedgerSegment segment in Plan(root, now))
            using (FileStream file = LedgerSource.OpenSegment(segment.Path))
            {
                LedgerFileStamp stamp = LedgerSource.Stamp(file);
                if (stamp.Length > LargestSegment || (segment.Index == 0 &&
                    Math.Abs((DateTime.FromFileTimeUtc(stamp.Created) - segment.PrefixUtc).TotalSeconds) > 60)) return false;
                Cursor c;
                if (!cursors.TryGetValue(segment.Path, out c)) continue;
                if (stamp.Length < c.GoodEnd || (c.SealedLength >= 0 && c.SealedLength != stamp.Length)) return false;
                if (c.Rejected.HasValue && c.Rejected.Value.SameObject(stamp) && c.Rejected.Value.Written == stamp.Written &&
                    c.Rejected.Value.Length == stamp.Length) return false;
                if (c.BadKind > 0 && !RepairedRow(file, c, scratch, now)) return false;
                if (permanentFailure == "incomplete-sealed-segment" && segment.Path == partialLineOwner)
                {
                    if (stamp.Length == 0) return false;
                    file.Position = stamp.Length - 1;
                    if (file.ReadByte() != '\n') return false;
                }
            }
            return true;
        }

        internal void Rewind()
        {
            if (knownLoss) return;
            foreach (Cursor c in cursors.Values)
            {
                c.Opened = false; c.Offset = 0; c.Checksum = HashStart; c.Boundary = null;
            }
            partialLineOwner = permanentFailure = null;
            Records = new LedgerRecords(role);
        }

        internal void Read(string root, DateTime now, byte[] scratch, ref int byteBudget)
        {
            if (permanentFailure != null) throw new LedgerIssue(permanentFailure);
            List<LedgerSegment> plan = Plan(root, now);
            for (int i = 0; i < plan.Count; i++)
            {
                LedgerSegment segment = plan[i];
                using (FileStream file = LedgerSource.OpenSegment(segment.Path))
                {
                    LedgerFileStamp stamp = LedgerSource.Stamp(file);
                    if (stamp.Length > LargestSegment) throw new LedgerIssue("coverage-limit");
                    Cursor cursor;
                    if (!cursors.TryGetValue(segment.Path, out cursor))
                    { cursor = new Cursor(); cursors.Add(segment.Path, cursor); }
                    if (!cursor.Opened)
                    {
                        if (segment.Index == 0 && Math.Abs((DateTime.FromFileTimeUtc(stamp.Created) - segment.PrefixUtc).TotalSeconds) > 60)
                            Lost("segment-origin-unverified");
                        if (stamp.Length < cursor.GoodEnd || (cursor.SealedLength >= 0 && stamp.Length != cursor.SealedLength))
                            Lost("log-replaced-or-truncated");
                        if (cursor.BadKind > 0 && !RepairedRow(file, cursor, scratch, now)) Lost("event-schema-or-time-unknown");
                        cursor.Stamp = stamp; cursor.Opened = true;
                    }
                    else
                    {
                        if (!cursor.Stamp.SameObject(stamp) || stamp.Length < cursor.Offset ||
                            (cursor.SealedLength >= 0 && stamp.Length != cursor.SealedLength)) Lost("log-replaced-or-truncated");
                        if (cursor.Offset > 0 && !Matches(cursor.Boundary, Boundary(file, cursor.Offset)))
                            Lost("log-replaced-or-truncated");
                        // NTFS may publish the final write time only on close. Accept that case
                        // after verifying the entire already-consumed prefix on the same handle.
                        if (cursor.Offset > 0 && stamp.Length == cursor.Offset && stamp.Written != cursor.Stamp.Written &&
                            !MatchesConsumedBytes(file, cursor, scratch)) Lost("log-replaced-or-truncated");
                    }
                    file.Position = cursor.Offset;
                    while (cursor.Offset < stamp.Length && byteBudget > 0)
                    {
                        int want = (int)Math.Min(Math.Min(scratch.Length, byteBudget), stamp.Length - cursor.Offset);
                        bool verifying = cursor.Offset < cursor.GoodEnd;
                        if (verifying) want = (int)Math.Min(want, cursor.GoodEnd - cursor.Offset);
                        if (cursor.BadKind > 0 && cursor.Offset == cursor.GoodEnd)
                            Records.RequireNext(cursor.BadKind, cursor.BadStamp, cursor.BadId, cursor.BadActive);
                        int n = file.Read(scratch, 0, want);
                        if (n <= 0) Lost("log-changed-during-read");
                        byteBudget -= n;
                        Records.Feed(scratch, n, born, now);
                        int good = Records.LastGoodEnd;
                        AddChecksum(ref cursor.Checksum, scratch, 0, good);
                        if (good > 0 && !verifying)
                        {
                            cursor.GoodEnd = cursor.Offset + good; cursor.GoodChecksum = cursor.Checksum; cursor.BadKind = 0;
                        }
                        if (Records.Failure != null)
                        {
                            if (verifying) { cursor.Rejected = stamp; Lost("log-replaced-or-truncated"); }
                            if (Records.LastKind == 0 || Records.Failure == "coverage-limit") knownLoss = true;
                            else if (cursor.BadKind == 0)
                            {
                                cursor.BadKind = Records.LastKind; cursor.BadStamp = Records.LastRecordUtc;
                                cursor.BadId = Records.LastRecordId; cursor.BadActive = Records.LastRecordActive;
                            }
                            Lost(Records.Failure);
                        }
                        partialLineOwner = Records.InLine ? segment.Path : null;
                        AddChecksum(ref cursor.Checksum, scratch, good, n);
                        cursor.Offset += n;
                        if (verifying && cursor.Offset == cursor.GoodEnd && cursor.Checksum != cursor.GoodChecksum)
                        { cursor.Rejected = stamp; Lost("log-replaced-or-truncated"); }
                    }
                    if (cursor.Offset != 0) cursor.Boundary = Boundary(file, cursor.Offset);
                    cursor.Stamp = stamp;
                    LedgerFileStamp after = LedgerSource.Stamp(file);
                    if (!after.SameObject(stamp) || after.Length < stamp.Length) Lost("log-changed-during-read");
                    if (after.Written != stamp.Written && after.Length == stamp.Length && !MatchesConsumedBytes(file, cursor, scratch))
                        Lost("log-changed-during-read");
                    if (cursor.Offset < after.Length) throw new LedgerIssue("catching-up");
                    if (cursor.BadKind > 0 && !Records.InLine) Lost("event-schema-or-time-unknown");
                    if (String.Equals(partialLineOwner, segment.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        if (i < plan.Count - 1) Lost("incomplete-sealed-segment");
                        throw new LedgerIssue("partial-log-line");
                    }
                    if (i < plan.Count - 1) cursor.SealedLength = cursor.Offset;
                }
            }
        }
    }
}
