using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopMonitor.Nearby
{
    internal enum LedgerRole { Main, Utility }

    internal sealed class LedgerRecords
    {
        private const string Clock = "####-##-##T##:##:##.###Z";
        private const string Drop = "[file-logger] dropped ";
        private const string MainHeader = Clock + " info [app-server-host] App server utility ";
        private const string EdgeHeader = Clock + " info [host-app-server-manager] thread_stream_view_activity_changed";
        private static readonly string[] MainPrefixes = { Drop, MainHeader + "started", MainHeader + "exited" };
        private static readonly string[] UtilityPrefixes = { Drop, EdgeHeader };
        private const string IdKey = "conversationId=";
        private const string FieldInitials = "achr";
        private static readonly string[][] EdgeFields = {
            new[] { "active=true", "active=false" },
            new[] { IdKey + "????????-????-????-????-????????????" },
            new[] { "historyAttached=true", "historyAttached=false" },
            new[] { "resumeState=needs_resume", "resumeState=resuming", "resumeState=resumed", "resumeState=null" }
        };
        private static readonly Regex SpawnField = new Regex(@"\A pid=([1-9][0-9]{0,9})\z", RegexOptions.CultureInvariant);
        private static readonly Regex ExitField = new Regex(@"\A code=(?:-?[0-9]{1,10}|null)\z", RegexOptions.CultureInvariant);

        private readonly LedgerRole role;
        private readonly string[] prefixes;
        private readonly Dictionary<Guid, DateTime> retainedSince = new Dictionary<Guid, DateTime>();
        private readonly byte[] time = new byte[24];
        // Only bytes matching a permitted field form enter this buffer. Utility records
        // release each token as soon as its typed value and presence have been checked.
        private readonly byte[] fields = new byte[64];
        private int matchMask, prefixPosition, selected, fieldLength;
        private int edgeField, fieldForms, seenFields;
        private int requiredKind;
        private DateTime? requiredStamp;
        private Guid requiredId;
        private bool? requiredActive;
        private bool inLine, invalidFields, edgeStarted, edgeClosed, edgeActive;
        private Guid edgeId;
        internal string Failure { get; private set; }
        internal int WriterPid { get; private set; }
        internal DateTime? WriterAnnouncedUtc { get; private set; }
        internal DateTime? LastSelectedUtc { get; private set; }
        internal int Count { get; private set; }
        internal int LastGoodEnd { get; private set; }
        internal int LastKind { get; private set; }
        internal DateTime? LastRecordUtc { get; private set; }
        internal Guid LastRecordId { get; private set; }
        internal bool? LastRecordActive { get; private set; }
        internal bool InLine { get { return inLine; } }
        internal void CopyRetention(out Guid[] ids, out DateTime[] starts)
        {
            ids = new Guid[retainedSince.Count]; starts = new DateTime[retainedSince.Count];
            int index = 0;
            foreach (KeyValuePair<Guid, DateTime> pair in retainedSince)
            {
                ids[index] = pair.Key; starts[index] = pair.Value; index++;
            }
            Array.Sort(ids, starts);
        }

        internal LedgerRecords(LedgerRole role)
        {
            this.role = role;
            prefixes = role == LedgerRole.Main ? MainPrefixes : UtilityPrefixes;
            ResetLine();
        }

        internal LedgerRecords ProbeNext()
        {
            return new LedgerRecords(role) { WriterPid = WriterPid, WriterAnnouncedUtc = WriterAnnouncedUtc,
                                             LastSelectedUtc = LastSelectedUtc };
        }

        internal void RequireNext(int kind, DateTime? stamp, Guid id, bool? active)
        { requiredKind = kind; requiredStamp = stamp; requiredId = id; requiredActive = active; }

        private void ClearFields()
        {
            if (fieldLength > 0) Array.Clear(fields, 0, fieldLength);
            fieldLength = 0;
        }

        private bool FinishEdgeField()
        {
            if (fieldLength == 0) return false;
            string[] choices = EdgeFields[edgeField];
            for (int i = 0; i < choices.Length; i++)
            {
                if ((fieldForms & (1 << i)) == 0 || choices[i].Length != fieldLength) continue;
                if (edgeField == 0) edgeActive = choices[i] == "active=true";
                if (edgeField == 1 && (!Guid.TryParseExact(Encoding.ASCII.GetString(fields, IdKey.Length, 36), "D", out edgeId) ||
                                       edgeId == Guid.Empty)) return false;
                seenFields |= 1 << edgeField;
                ClearFields();
                return true;
            }
            return false;
        }

        private bool ReadEdgeByte(byte value)
        {
            if (edgeClosed) return false;
            if (!edgeStarted) { edgeStarted = true; return value == ' '; }
            if (value == ' ' || value == '\r')
            {
                if (!FinishEdgeField()) return false;
                edgeClosed = value == '\r';
                return edgeClosed == (seenFields == (1 << EdgeFields.Length) - 1);
            }
            if (fieldLength == 0)
            {
                edgeField = FieldInitials.IndexOf((char)value);
                if (edgeField < 0 || (seenFields & (1 << edgeField)) != 0) return false;
                fieldForms = (1 << EdgeFields[edgeField].Length) - 1;
            }
            string[] choices = EdgeFields[edgeField];
            for (int i = 0; i < choices.Length; i++)
            {
                if ((fieldForms & (1 << i)) == 0) continue;
                string form = choices[i];
                if (fieldLength >= form.Length) { fieldForms &= ~(1 << i); continue; }
                char c = form[fieldLength];
                bool fits = c == '?' ? (value >= '0' && value <= '9') || (value >= 'A' && value <= 'F') ||
                                       (value >= 'a' && value <= 'f') : value == c;
                if (!fits) fieldForms &= ~(1 << i);
            }
            if (fieldForms == 0) return false;
            fields[fieldLength++] = value;
            return true;
        }

        private bool ReadMainByte(byte value)
        {
            string key = selected == 1 ? " pid=" : " code=";
            int p = fieldLength, n = p - key.Length;
            bool fits;
            if (n < 0) fits = value == key[p];
            else if (value == '\r') fits = n > 0 && n <= 11;
            else if (selected == 2 && n < 4 && (n == 0 || fields[key.Length] == 'n') && value == "null"[n]) fits = true;
            else if (selected == 2 && n == 0 && value == '-') fits = true;
            else fits = n <= 10 && value >= '0' && value <= '9';
            if (fits) fields[fieldLength++] = value;
            return fits;
        }

        private void ResetLine()
        {
            matchMask = (1 << prefixes.Length) - 1; prefixPosition = 0; selected = -1;
            Array.Clear(time, 0, time.Length);
            ClearFields();
            seenFields = 0; edgeId = Guid.Empty;
            inLine = invalidFields = edgeStarted = edgeClosed = edgeActive = false;
        }

        private void Piece(byte[] bytes, int from, int to)
        {
            if (to > from) inLine = true;
            while (from < to && selected < 0 && matchMask != 0)
            {
                byte value = bytes[from++];
                for (int k = 0; k < prefixes.Length; k++)
                {
                    if ((matchMask & (1 << k)) == 0) continue;
                    string prefix = prefixes[k];
                    char expected = prefix[prefixPosition];
                    bool matches = expected == '#' ? (value >= '0' && value <= '9') : value == expected;
                    if (!matches) matchMask &= ~(1 << k);
                    else if (prefixPosition + 1 == prefix.Length) { selected = k; break; }
                }
                if ((matchMask & ~1) != 0 && prefixPosition < time.Length) time[prefixPosition] = value;
                prefixPosition++;
            }
            if (selected <= 0 || invalidFields) return;
            for (; from < to; from++)
            {
                byte value = bytes[from];
                if (fieldLength == fields.Length || !(role == LedgerRole.Main ? ReadMainByte(value) : ReadEdgeByte(value)))
                { ClearFields(); invalidFields = true; return; }
            }
        }

        internal void Feed(byte[] bytes, int count, DateTime firstPossible, DateTime sampleTime)
        {
            LastGoodEnd = 0;
            int i = 0;
            while (i < count && Failure == null)
            {
                int nl = Array.IndexOf(bytes, (byte)10, i, count - i);
                int end = nl < 0 ? count : nl;
                Piece(bytes, i, end);
                if (nl < 0) break;
                CompleteLine(firstPossible, sampleTime);
                LastRecordId = edgeId;
                LastRecordActive = (seenFields & 1) == 0 ? (bool?)null : edgeActive;
                if (requiredKind > 0 && Failure == null && (LastKind != requiredKind ||
                    (requiredStamp.HasValue && LastRecordUtc != requiredStamp) ||
                    (requiredId != Guid.Empty && LastRecordId != requiredId) ||
                    (requiredActive.HasValue && LastRecordActive != requiredActive))) Failure = "event-schema-or-time-unknown";
                requiredKind = 0;
                if (Failure == null) LastGoodEnd = nl + 1;
                ResetLine(); i = nl + 1;
            }
        }

        private void CompleteLine(DateTime firstPossible, DateTime sampleTime)
        {
            LastKind = selected; LastRecordUtc = null;
            if (selected == 0) { Failure = "log-history-gap"; return; }
            if (selected < 0) return;
            DateTime stamp;
            if (!DateTime.TryParseExact(Encoding.ASCII.GetString(time), "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                   CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out stamp) ||
                stamp < firstPossible.AddSeconds(-1) || stamp > sampleTime.AddSeconds(2) ||
                (LastSelectedUtc.HasValue && stamp < LastSelectedUtc.Value))
            { Failure = "event-schema-or-time-unknown"; return; }
            LastRecordUtc = stamp;
            if (invalidFields) { Failure = "event-schema-or-time-unknown"; return; }
            if (role == LedgerRole.Main)
            {
                int n = fieldLength > 0 && fields[fieldLength - 1] == '\r' ? fieldLength - 1 : fieldLength;
                string body = Encoding.ASCII.GetString(fields, 0, n);
                if (selected == 1)
                {
                    Match m = SpawnField.Match(body); int pid;
                    if (!m.Success || !Int32.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out pid) ||
                        (WriterPid != 0 && (pid != WriterPid || WriterAnnouncedUtc != stamp)))
                    { Failure = "writer-lifecycle-ambiguous"; return; }
                    WriterPid = pid; WriterAnnouncedUtc = stamp;
                }
                else
                {
                    if (!ExitField.IsMatch(body)) { Failure = "writer-lifecycle-ambiguous"; return; }
                    WriterPid = 0; WriterAnnouncedUtc = null;
                }
            }
            else
            {
                if ((!edgeClosed && !FinishEdgeField()) || seenFields != (1 << EdgeFields.Length) - 1)
                { Failure = "event-schema-or-time-unknown"; return; }
                if (!edgeActive) retainedSince.Remove(edgeId);
                else if (!retainedSince.ContainsKey(edgeId))
                {
                    if (retainedSince.Count >= 8192) { Failure = "coverage-limit"; return; }
                    retainedSince.Add(edgeId, stamp);
                }
            }
            if (Count < Int32.MaxValue) Count++;
            LastSelectedUtc = stamp;
        }
    }
}
