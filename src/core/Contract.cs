using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace DesktopMonitor
{
    [Flags]
    public enum UsageFields
    {
        None = 0, Input = 1, Cached = 2, Output = 4, Reasoning = 8, Total = 16,
        Context = 32, Capacity = 64, Composition = 128
    }

    // Published objects are immutable by convention. Only a worker's unpublished builder mutates.
    public sealed class Usage
    {
        public long? Input, Cached, Output, Reasoning, Total;
        public bool CachePairIncomplete;
        internal UsageFields Rejected;
        public long? Miss { get { return !CachePairIncomplete && Input.HasValue && Cached.HasValue && Cached.Value >= 0 && Cached.Value <= Input.Value ? Input - Cached : null; } }
        public double? Hit { get { return Input > 0 && Miss.HasValue ? (double?) (100d * Cached.Value / Input.Value) : null; } }
        public bool Any { get { return Input.HasValue || Output.HasValue || Total.HasValue || Cached.HasValue || Reasoning.HasValue; } }
        internal UsageFields Fields
        {
            get { return (Input.HasValue ? UsageFields.Input : 0) | (Cached.HasValue ? UsageFields.Cached : 0) |
                (Output.HasValue ? UsageFields.Output : 0) | (Reasoning.HasValue ? UsageFields.Reasoning : 0) |
                (Total.HasValue ? UsageFields.Total : 0); }
        }
        public Usage Copy() { return (Usage)MemberwiseClone(); }
    }
    public sealed class RequestPoint
    {
        public DateTime At; // UTC observation timestamp for existing chart callers.
        public string TurnId, RootTurnId, Model, Effort, Tier;
        public string ThreadId, SessionId, ResponseId, EvidenceKind, Status;
        public string ModelSource, EffortSource, TierSource;
        public string ActualModel, ActualEffort, ActualTier, ActualModelSource, ActualEffortSource, ActualTierSource;
        public long Sequence, TurnSequence;
        public long? OwnerTurnSequence, ConfirmedSequence, TurnRequestSequence;
        public bool IsConfirmedRequest;
        public DateTime? ObservedAt, Start, End;
        public long? DurationMs;
        public Usage Usage = new Usage();
        public long? Context, Capacity;
        public bool EstimatedContext, Derived; // Derived marks a delta calculated from adjacent cumulative counters.
        internal RequestPoint Copy() { var c = (RequestPoint)MemberwiseClone(); c.Usage = Usage.Copy(); return c; }
    }
    public sealed class TurnPoint
    {
        public string Id, RootTurnId, Model, Effort, Status;
        public long Sequence;
        public string ThreadId, Tier, ModelSource, EffortSource, TierSource;
        public string ActualModel, ActualEffort, ActualTier, ActualModelSource, ActualEffortSource, ActualTierSource;
        public string ConfiguredPairState, AbortReason;
        public string ContextModel, ContextEffort, ContextTier, ControlEffort, ControlEffortSource;
        public string Trigger;
        public bool InferredId, TerminalConflict;
        public Usage ReportedUsage;
        public DateTime? ReportedUsageAt;
        public ReasoningStats Stats = new ReasoningStats();
        public RequestPoint LastConfirmed;
        public DateTime? Start, End;
        public string StartSource, EndSource;
        public long? DurationMs, FirstTokenMs;
        public long Requests;
        public Usage Usage = new Usage();
        public bool UserInitiated;
        public bool RootConflict;
        internal TurnPoint Copy()
        { var c = (TurnPoint)MemberwiseClone(); c.Usage = Usage.Copy(); c.ReportedUsage = ReportedUsage == null ? null : ReportedUsage.Copy(); return c; }
    }
    public sealed class CompactPoint
    {
        public DateTime At;
        public string ThreadId, TurnId, RootTurnId;
        public long? Before, After; // Nearest comparable observed snapshots; no invented post-compaction value.
        public DateTime? BeforeAt, AfterAt;
        public bool BeforeEstimated, AfterEstimated;
        public string Trigger; // unknown unless explicitly logged
    }
    public sealed class ContextPoint
    {
        public DateTime At;
        public long? Tokens, Capacity;
        public bool Estimated; // A null Tokens sample marks a discontinuity (e.g. compacted, awaiting a new measurement).
    }
    public sealed class LimitWindow
    {
        public double? Used;
        public long? Minutes;
        public DateTime? Reset;
    }
    public sealed class LimitPoint
    {
        public string Id;
        public DateTime At;
        public LimitWindow Primary, Secondary;
    }
    public sealed class CompositionRow
    {
        public string Key, Label, Source;
        public long? Tokens;
    }
    public sealed class DayPoint
    {
        public DateTime Day; // Local calendar date (Unspecified).
        public string Model, Effort, Project;
        public long Requests;
        public Usage Usage = new Usage();
    }
    public sealed class SessionData
    {
        internal ReadFileStamp? ArchiveIdentity;
        public string Id, Title, Project, ParentId, AgentPath, AgentRole, Kind, CliVersion, ForkedFrom;
        public string Model, Effort, Tier, ActualModel, ActualEffort, ActualTier, ModelSource, EffortSource, TierSource;
        public string ThreadModel, ThreadEffort, ThreadTier;
        public DateTime? ThreadSettingsAt;
        public string CurrentTurnId, RootTurnId, Status, Notice;
        // Fixed, non-sensitive diagnostic for the current observation. Null on an ordinary rollout.
        public string UsageCompatibility;
        public DateTime? Created, Activity, UsageAt, ContextAt, SettingsAt;
        public long? Context, Capacity, Theoretical, Threshold;
        public bool ContextEstimated, Loaded, Archived, Partial, AttributionUncertain, AmbiguousSource;
        public long Requests, TurnCount, UserTurns, Compressions, Errors, Skipped, ToolCount;
        public long EndedUserTurnsWithUsage;
        public long? EndedUserTurnTokens;
        public long? ToolDurationMs, TotalTurnDurationMs;
        public Usage Total = new Usage();
        public RequestPoint Last;
        public RequestPoint LastConfirmed;
        public ReasoningStats Stats = new ReasoningStats();
        public TurnPoint CurrentTurn, LastCompletedUserTurn;
        public LimitPoint Limits;
        public RequestPoint[] Samples = new RequestPoint[0];
        public TurnPoint[] Turns = new TurnPoint[0];
        public TurnPoint[] TurnIndex = new TurnPoint[0]; // All decoded turns, including outside the display tail.
        public CompactPoint[] Compacts = new CompactPoint[0];
        public ContextPoint[] ContextHistory = new ContextPoint[0];
        public AgentEvidencePoint[] AgentEvidence = new AgentEvidencePoint[0];
        public AgentLineage AgentLineage;
        public bool AgentEvidenceLimited;
        public CompositionRow[] Composition = new CompositionRow[0];
        public DayPoint[] Days = new DayPoint[0];
        public UsageFields AvailableUsageFields
        {
            get
            {
                UsageFields fields = Total == null ? UsageFields.None : Total.Fields;
                if (Context.HasValue) fields |= UsageFields.Context;
                if (Capacity > 0) fields |= UsageFields.Capacity;
                if (Composition != null && Array.Exists(Composition, row => row != null && row.Tokens.HasValue))
                    fields |= UsageFields.Composition;
                return fields;
            }
        }
        internal void HideCurrentUsage(string reason)
        {
            UsageCompatibility = reason;
            Context = Capacity = null;
            ContextAt = UsageAt = null;
            ContextEstimated = false;
            Total = new Usage();
            Stats = Stats.Copy(); Stats.Partial = Stats.CoverageGap = true; Stats.CompressionCoverageComplete = false;
            Composition = new CompositionRow[0];
            Partial = true;
        }
        public SessionData ShallowCopy() { return (SessionData)MemberwiseClone(); }
    }
    public sealed class MonitorFrame
    {
        public long Revision, BytesRead;
        public bool Paused, Scanning, HistoryComplete, HistoryRequested, ReaderStopped;
        public int HistoryDays, FilesDiscovered, Failures;
        public DateTime? Updated;
        public string Note;
        public SessionData[] Sessions = new SessionData[0];
    }
    // Only schema fields explicitly requested by the caller are projected into snapshot objects.
    internal static class J
    {
        public static IDictionary<string, object> Map(object o) { return o as IDictionary<string, object>; }
        public static object Get(IDictionary<string,object> d, string k)
        {
            object v; return d != null && d.TryGetValue(k, out v) ? v : null;
        }
        public static IDictionary<string,object> Obj(IDictionary<string,object> d, string k) { return Map(Get(d,k)); }
        public static string Str(IDictionary<string,object> d, string k) { return Get(d,k) as string; }
        public static long? Num(IDictionary<string,object> d, string k)
        {
            object v=Get(d,k); if (!(v is int || v is long || v is uint || v is short || v is byte)) return null;
            long n=Convert.ToInt64(v,CultureInfo.InvariantCulture); return n >= 0 ? (long?)n : null;
        }
        public static double? Real(IDictionary<string,object> d, string k)
        {
            object v=Get(d,k);
            if (!(v is int || v is long || v is double || v is decimal || v is float)) return null;
            double x=Convert.ToDouble(v,CultureInfo.InvariantCulture); return double.IsNaN(x)||double.IsInfinity(x)?null:(double?)x;
        }
        public static DateTime? Time(string s)
        {
            DateTimeOffset value;
            return DateTimeOffset.TryParse(s,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out value)?(DateTime?)value.UtcDateTime:null;
        }
        public static DateTime? Unix(long? n, bool ms)
        {
            if (!n.HasValue) return null;
            try { var epoch=new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc); return ms?epoch.AddMilliseconds(n.Value):epoch.AddSeconds(n.Value); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        public static string Id(string text)
        {
            Guid v; return Guid.TryParseExact(text,"D",out v) && v!=Guid.Empty?v.ToString("D"):null;
        }
    }
}
