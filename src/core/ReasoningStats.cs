using System;
using System.Collections.Generic;

namespace DesktopMonitor
{
    // Counts are observations through the decoded prefix. A receipt can also be written for an
    // incomplete response with provider-reported spending. It does not establish request success.
    public sealed class ReasoningStats
    {
        public long UsageEvents, ConfirmedRequests, ReasoningSamples, ReasoningRequests, Compressions;
        public long ActualModelRequests, ActualEffortRequests, ActualTierRequests, ActualPairRequests;
        public long AstraMaxRequests, MismatchAstraMaxRequests, ConfiguredPairRequests;
        public long ConfiguredAstraMaxRequests, MismatchConfiguredAstraMaxRequests;
        public long LegacyEvents { get { return UsageEvents - ConfirmedRequests; } }
        public bool Partial, CoverageGap, CompressionCoverageComplete;
        public bool RoutingObserved;
        public bool ModelChanged, EffortChanged, TierChanged, ModelSettingsChanged, EffortSettingsChanged, TierSettingsChanged;
        public bool SettingsChanged { get { return ModelSettingsChanged || EffortSettingsChanged || TierSettingsChanged; } }
        public bool ConfirmedSwitch { get { return ModelChanged || EffortChanged || TierChanged; } }
        public bool Mixed; // Multiple observed effective values. Combining independent turns is not a turn switch.
        public long? MaxReasoning;
        internal decimal ReasoningNumerator;
        internal string OneModel, OneEffort, OneTier;
        public Usage Usage = new Usage();
        public double? AverageReasoning
        { get { return ReasoningRequests == 0 ? null : (double?)(ReasoningNumerator / ReasoningRequests); } }
        public double? ReasoningShare
        {
            get
            {
                return !CoverageGap && Usage.Output > 0 && Usage.Reasoning.HasValue && Usage.Reasoning <= Usage.Output
                    ? (double?)(100m * Usage.Reasoning.Value / Usage.Output.Value) : null;
            }
        }

        // Inputs must be disjoint. Keep exact numerators and denominators instead of averaging ratios.
        public static ReasoningStats Combine(IEnumerable<ReasoningStats> scopes)
        {
            var result = new ReasoningStats { CompressionCoverageComplete = true };
            bool seen = false;
            if (scopes != null) foreach (var s in scopes)
            {
                if (s == null) { result.Partial = result.CoverageGap = true; result.CompressionCoverageComplete = false; continue; }
                seen = true;
                result.Usage = Merge(result.Usage, s.Usage, result.UsageEvents, s.UsageEvents);
                result.UsageEvents += s.UsageEvents; result.ConfirmedRequests += s.ConfirmedRequests;
                result.ReasoningRequests += s.ReasoningRequests; result.ReasoningSamples += s.ReasoningSamples;
                result.ReasoningNumerator += s.ReasoningNumerator; result.Compressions += s.Compressions;
                if (s.MaxReasoning.HasValue && (!result.MaxReasoning.HasValue || s.MaxReasoning > result.MaxReasoning))
                    result.MaxReasoning = s.MaxReasoning;
                result.ActualModelRequests += s.ActualModelRequests; result.ActualEffortRequests += s.ActualEffortRequests;
                result.ActualTierRequests += s.ActualTierRequests; result.ActualPairRequests += s.ActualPairRequests;
                result.AstraMaxRequests += s.AstraMaxRequests; result.MismatchAstraMaxRequests += s.MismatchAstraMaxRequests;
                result.ConfiguredPairRequests += s.ConfiguredPairRequests; result.ConfiguredAstraMaxRequests += s.ConfiguredAstraMaxRequests;
                result.MismatchConfiguredAstraMaxRequests += s.MismatchConfiguredAstraMaxRequests;
                result.Partial |= s.Partial; result.CoverageGap |= s.CoverageGap;
                result.RoutingObserved |= s.RoutingObserved;
                result.CompressionCoverageComplete &= s.CompressionCoverageComplete;
                result.ModelChanged |= s.ModelChanged; result.EffortChanged |= s.EffortChanged; result.TierChanged |= s.TierChanged;
                result.ModelSettingsChanged |= s.ModelSettingsChanged; result.EffortSettingsChanged |= s.EffortSettingsChanged;
                result.TierSettingsChanged |= s.TierSettingsChanged;
                result.Mixed |= s.Mixed;
                result.Mixed |= Different(ref result.OneModel, s.OneModel);
                result.Mixed |= Different(ref result.OneEffort, s.OneEffort);
                result.Mixed |= Different(ref result.OneTier, s.OneTier);
            }
            if (!seen) result.CompressionCoverageComplete = false;
            return result;
        }

        internal static bool Different(ref string previous, string value)
        {
            if (value == null) return false;
            if (previous != null) return !String.Equals(previous, value, StringComparison.Ordinal);
            previous = value;
            return false;
        }
        private static Usage Merge(Usage a, Usage b, long countA, long countB)
        {
            if (countB == 0) return a;
            if (countA == 0) return b.Copy();
            return new Usage { Input = Sum(a.Input,b.Input), Cached = Sum(a.Cached,b.Cached),
                Output = Sum(a.Output,b.Output), Reasoning = Sum(a.Reasoning,b.Reasoning), Total = Sum(a.Total,b.Total),
                CachePairIncomplete = a.CachePairIncomplete || b.CachePairIncomplete };
        }
        private static long? Sum(long? a, long? b)
        { return a.HasValue && b.HasValue && a.Value <= long.MaxValue - b.Value ? a + b : null; }
        internal ReasoningStats Copy() { var d = (ReasoningStats)MemberwiseClone(); d.Usage = Usage.Copy(); return d; }
    }
}
