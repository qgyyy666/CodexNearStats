using System;
using System.Collections.Generic;
using System.Drawing;

#if NEARBY_STANDALONE_LIBRARY
// The external test executable exercises the exact standalone DLL, including its native window implementation.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DesktopMonitor.Nearby.Probe")]
#endif

namespace DesktopMonitor.Nearby
{
    public enum IndicatorSide { Left, Right, Above, Below }

    public sealed class IndicatorSegment
    {
        public readonly string Label;
        public readonly long Tokens;
        public readonly Color Color;

        public IndicatorSegment(string label, long tokens, Color color)
        {
            Label = label;
            Tokens = tokens;
            Color = color;
        }
    }

    public sealed class IndicatorAgent
    {
        public readonly string Label;
        public readonly long? Reasoning, Output;

        public IndicatorAgent(string label, long? reasoning, long? output)
        {
            Label = label;
            Reasoning = reasoning;
            Output = output;
        }
    }

    // A projected reporting window. Unknown counters stay null, including before the first receipt.
    public sealed class IndicatorReasoning
    {
        public string Model, Effort, Speed, State, Scope, Note, LastModel, LastEffort;
        public long? Compressions, Reasoning, Output, LastReasoning, LastOutput, Requests, PeakReasoning;
        public decimal? MeanReasoning;
        public bool ShareUnavailable;
        public IndicatorAgent[] Agents = new IndicatorAgent[0];

        internal IndicatorReasoning Copy()
        {
            var copy = (IndicatorReasoning)MemberwiseClone();
            copy.Agents = Agents == null ? new IndicatorAgent[0] : (IndicatorAgent[])Agents.Clone();
            return copy;
        }

        internal bool SameValues(IndicatorReasoning other)
        {
            if (other == null || Model != other.Model || Effort != other.Effort || Speed != other.Speed ||
                State != other.State || Scope != other.Scope || Note != other.Note || LastModel != other.LastModel ||
                LastEffort != other.LastEffort || Compressions != other.Compressions ||
                Reasoning != other.Reasoning || Output != other.Output || LastReasoning != other.LastReasoning ||
                LastOutput != other.LastOutput || Requests != other.Requests || PeakReasoning != other.PeakReasoning ||
                MeanReasoning != other.MeanReasoning || ShareUnavailable != other.ShareUnavailable) return false;
            int count = Agents == null ? 0 : Agents.Length;
            if (count != (other.Agents == null ? 0 : other.Agents.Length)) return false;
            for (int i = 0; i < count; i++)
            {
                var a = Agents[i];
                var b = other.Agents[i];
                if (ReferenceEquals(a, b)) continue;
                if (a == null || b == null || a.Label != b.Label || a.Reasoning != b.Reasoning || a.Output != b.Output) return false;
            }
            return true;
        }
    }

    public sealed class IndicatorSnapshot
    {
        public long? ContextUsed, ContextLimit, TotalInput, TotalOutput, TotalReasoning, CacheHit, CacheMiss;
        public int? NativePercent;
        public bool ContextEstimated, PartsFromLastSample;
        public bool? DarkTheme;
        public string ContextNote, UsageNote;
        public IndicatorSegment[] ContextSegments = new IndicatorSegment[0];
        public IndicatorReasoning Reasoning;

        internal IndicatorSnapshot Copy()
        {
            var copy = (IndicatorSnapshot)MemberwiseClone();
            copy.ContextSegments = ContextSegments == null ? new IndicatorSegment[0] : (IndicatorSegment[])ContextSegments.Clone();
            copy.Reasoning = Reasoning == null ? null : Reasoning.Copy();
            return copy;
        }

        internal bool HasSameValues(IndicatorSnapshot next)
        {
            if (next == null || ContextUsed != next.ContextUsed || ContextLimit != next.ContextLimit || ContextEstimated != next.ContextEstimated || NativePercent!=next.NativePercent || PartsFromLastSample!=next.PartsFromLastSample ||
                TotalInput != next.TotalInput || TotalOutput != next.TotalOutput || TotalReasoning != next.TotalReasoning ||
                CacheHit != next.CacheHit || CacheMiss != next.CacheMiss || DarkTheme != next.DarkTheme ||
                ContextNote != next.ContextNote || UsageNote != next.UsageNote ||
                (Reasoning == null ? next.Reasoning != null : !Reasoning.SameValues(next.Reasoning))) return false;
            int count = next.ContextSegments == null ? 0 : next.ContextSegments.Length;
            if ((ContextSegments == null ? 0 : ContextSegments.Length) != count) return false;
            for (int i = 0; i < count; i++)
            {
                var a = ContextSegments[i];
                var b = next.ContextSegments[i];
                if (ReferenceEquals(a, b)) continue;
                if (a == null || b == null || a.Tokens != b.Tokens || a.Label != b.Label || a.Color != b.Color) return false;
            }
            return true;
        }

        internal decimal? ContextFraction
        {
            get {
                if(ContextUsed>=0&&ContextLimit>0)return (decimal)ContextUsed.Value/ContextLimit.Value;
                return NativePercent>=0&&NativePercent<=100?(decimal?)((decimal)NativePercent.Value/100):null;
            }
        }

        internal long? ContextRemaining
        {
            get { return ContextUsed >= 0 && ContextLimit > 0 ? (long?)Math.Max(0L, ContextLimit.Value - ContextUsed.Value) : null; }
        }

        internal decimal? CacheFraction
        {
            get
            {
                if (!(CacheHit >= 0) || !(CacheMiss >= 0)) return null;
                decimal input = (decimal)CacheHit.Value + CacheMiss.Value;
                if (input <= 0 || (TotalInput.HasValue && input != TotalInput.Value)) return null;
                return CacheHit.Value / input;
            }
        }
    }

    internal sealed class LegendEntry
    {
        internal string Label;
        internal decimal Tokens;
        internal Color Color;
    }

    internal sealed class CardPlan
    {
        internal Rectangle Bounds;
        internal float Scale;
        internal int Width, Height, Columns, LegendTop, NoteTop, ContextNoteLines, UsageNoteLines, Divider, UsageTop, CacheTop, HitTop, FooterTop;
        internal int DisplayedCategories, LegendRowHeight;
        internal decimal EstimatedTotal;
        internal LegendEntry[] Entries;
        internal ReasonCardPlan Reason;
    }

    internal enum ReasonView { Pending, Minimum, Brief, Compact, Full }

    internal sealed class ReasonCardPlan
    {
        internal ReasonView View;
        internal int TurnTop, LastIdentityTop, ReasonNoteTop, ReasonNoteLines, AgentTop, AgentRows, ContextTop;
        internal IndicatorAgent[] Agents;
        internal string ContextNote;
    }

    internal static class IndicatorGeometry
    {
        private const int CardWidth = 392;
        internal static int Px(float logical, float scale)
        {
            return Math.Max(1, (int)Math.Round(logical * scale, MidpointRounding.AwayFromZero));
        }

        private static int Clamp(int x, int min, int max) { return Math.Max(min, Math.Min(x, max)); }

        private static Rectangle Beside(Rectangle anchor, Size size, Rectangle area, IndicatorSide side, int gap)
        {
            int x = anchor.Left + (anchor.Width - size.Width) / 2;
            int y = anchor.Top + (anchor.Height - size.Height) / 2;
            switch (side)
            {
                case IndicatorSide.Left: x = anchor.Left - size.Width - gap; break;
                case IndicatorSide.Right: x = anchor.Right + gap; break;
                case IndicatorSide.Above: y = anchor.Top - size.Height - gap; break;
                case IndicatorSide.Below: y = anchor.Bottom + gap; break;
            }
            if (side == IndicatorSide.Left || side == IndicatorSide.Right)
                y = Clamp(y, area.Top, area.Bottom - size.Height);
            else x = Clamp(x, area.Left, area.Right - size.Width);
            return new Rectangle(new Point(x, y), size);
        }

        internal static Rectangle SideIcon(Rectangle anchor, Rectangle area, float scale, IndicatorSide side)
        {
            if (side < IndicatorSide.Left || side > IndicatorSide.Below || !area.IntersectsWith(anchor)) return Rectangle.Empty;
            int edge = Px(16, scale);
            Rectangle r = Beside(anchor, new Size(edge, edge), area, side, Px(3, scale));
            return area.Contains(r) && !r.IntersectsWith(anchor) ? r : Rectangle.Empty;
        }

        internal static bool Clear(Rectangle bounds, Rectangle[] protectedBounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return false;
            if (protectedBounds != null)
                foreach (Rectangle control in protectedBounds)
                    if (control.Width > 0 && control.Height > 0 && control.IntersectsWith(bounds)) return false;
            return true;
        }

        internal static Rectangle Icon(Rectangle anchor, Rectangle area, float scale, IndicatorSide side,
            Rectangle[] protectedBounds = null, int allowedSides = 15, Rectangle[] verifiedSides = null)
        {
            if (side < IndicatorSide.Left || side > IndicatorSide.Below) side = IndicatorSide.Right;
            IndicatorSide opposite = side == IndicatorSide.Left ? IndicatorSide.Right : side == IndicatorSide.Right ?
                IndicatorSide.Left : side == IndicatorSide.Above ? IndicatorSide.Below : IndicatorSide.Above;
            foreach (var choice in new[] { side, opposite, IndicatorSide.Above, IndicatorSide.Below, IndicatorSide.Left, IndicatorSide.Right })
            {
                int i = (int)choice;
                if ((allowedSides & (1 << i)) == 0) continue;
                var candidate = SideIcon(anchor, area, scale, choice);
                if (Clear(candidate, protectedBounds) && (verifiedSides == null || (verifiedSides.Length == 4 && verifiedSides[i] == candidate)))
                    return candidate;
            }
            return Rectangle.Empty;
        }

        internal static CardPlan Card(Rectangle icon, Rectangle area, float scale, IndicatorSnapshot data, Rectangle[] protectedBounds = null)
        {
            var entries = new List<LegendEntry>();
            if (data.ContextSegments != null) foreach (var segment in data.ContextSegments)
                if (segment != null && segment.Tokens >= 0 && !string.IsNullOrWhiteSpace(segment.Label))
                    entries.Add(new LegendEntry { Label = segment.Label, Tokens = segment.Tokens, Color = segment.Color });
            IndicatorAgent[] agents = null;
            decimal total = 0;
            if (data.Reasoning != null)
            {
                var rows = new List<IndicatorAgent>();
                if (data.Reasoning.Agents != null)
                    foreach (var a in data.Reasoning.Agents)
                        if (a != null && !string.IsNullOrWhiteSpace(a.Label)) rows.Add(a);
                agents = rows.ToArray();
                foreach (var entry in entries) total += entry.Tokens;
            }

            int gap = Px(5, scale);
            int bestScore = -1;
            CardPlan best = null;
            foreach (var side in new[] { IndicatorSide.Above, IndicatorSide.Below, IndicatorSide.Left, IndicatorSide.Right })
            {
                Rectangle region = area;
                switch (side)
                {
                    case IndicatorSide.Above: region = Rectangle.FromLTRB(area.Left, area.Top, area.Right, icon.Top - gap); break;
                    case IndicatorSide.Below: region = Rectangle.FromLTRB(area.Left, icon.Bottom + gap, area.Right, area.Bottom); break;
                    case IndicatorSide.Left: region = Rectangle.FromLTRB(area.Left, area.Top, icon.Left - gap, area.Bottom); break;
                    case IndicatorSide.Right: region = Rectangle.FromLTRB(icon.Right + gap, area.Top, area.Right, area.Bottom); break;
                }
                foreach (Rectangle free in PlacementRegions(region, protectedBounds))
                {
                    var plan = data.Reasoning == null ? Plan(free.Size, scale, data, entries) :
                        ReasonPlan(free.Size, scale, data, entries, total, agents);
                    if (plan == null) continue;
                    var size = new Size(Px(plan.Width, plan.Scale), Px(plan.Height, plan.Scale));
                    int x = Clamp(icon.Right - size.Width, free.Left, free.Right - size.Width);
                    int y = Clamp(icon.Bottom - size.Height, free.Top, free.Bottom - size.Height);
                    if (side == IndicatorSide.Above) y = free.Bottom - size.Height;
                    if (side == IndicatorSide.Below) y = free.Top;
                    if (side == IndicatorSide.Left) x = free.Right - size.Width;
                    if (side == IndicatorSide.Right) x = free.Left;
                    plan.Bounds = new Rectangle(new Point(x, y), size);
                    if (!free.Contains(plan.Bounds) || plan.Bounds.IntersectsWith(icon) || !Clear(plan.Bounds, protectedBounds)) continue;
                    // Prefer a complete legend at a readable scale, then larger text. An equally good first choice stays in place.
                    int score = (int)Math.Round(10000 * plan.Scale / scale) + plan.DisplayedCategories * 15 + plan.Width / 12;
                    if (plan.Reason != null)
                        score += (int)plan.Reason.View * 30000 + plan.Reason.AgentRows * 20;
                    else if (plan.DisplayedCategories == entries.Count && plan.Scale >= .88f * scale) score += 10000;
                    if (score > bestScore) { best = plan; bestScore = score; }
                    if (free == region) break; // A safe original fit keeps the existing alignment and text size.
                }
            }
            return best;
        }

        // At most five layouts per side. Keep the existing placement when it clears the
        // controls, then try the four strips outside their bounding box on this side.
        private static IEnumerable<Rectangle> PlacementRegions(Rectangle region, Rectangle[] controls)
        {
            if (region.Width <= 0 || region.Height <= 0) yield break;
            yield return region;
            Rectangle blocked = Rectangle.Empty;
            if (controls != null) foreach (Rectangle control in controls)
            {
                var clipped = Rectangle.Intersect(region, control);
                if (clipped.Width > 0 && clipped.Height > 0) blocked = blocked.IsEmpty ? clipped : Rectangle.Union(blocked, clipped);
            }
            if (blocked.IsEmpty) yield break;
            if (blocked.Top > region.Top) yield return Rectangle.FromLTRB(region.Left, region.Top, region.Right, blocked.Top);
            if (blocked.Bottom < region.Bottom) yield return Rectangle.FromLTRB(region.Left, blocked.Bottom, region.Right, region.Bottom);
            if (blocked.Left > region.Left) yield return Rectangle.FromLTRB(region.Left, region.Top, blocked.Left, region.Bottom);
            if (blocked.Right < region.Right) yield return Rectangle.FromLTRB(blocked.Right, region.Top, region.Right, region.Bottom);
        }

        private static int NoteLines(string note, int width)
        {
            if (string.IsNullOrWhiteSpace(note)) return 0;
            float advance = 0;
            foreach (char ch in note)
            {
                if (ch == '\n' || ch == '\r') return 2;
                advance += ch < 256 ? 6.8f : 11.4f;
                if (advance > width - 6) return 2;
            }
            return 1;
        }

        private static bool HasReading(IndicatorSnapshot s, int entries, int agents)
        {
            var r = s.Reasoning;
            return r.Reasoning >= 0 || r.Output >= 0 || r.Requests >= 0 || r.LastReasoning >= 0 || r.LastOutput >= 0 ||
                r.MeanReasoning >= 0 || r.PeakReasoning >= 0 || r.Compressions >= 0 || s.ContextFraction.HasValue ||
                s.ContextUsed >= 0 || s.ContextLimit > 0 || s.TotalInput >= 0 || s.TotalOutput >= 0 || s.TotalReasoning >= 0 ||
                s.CacheHit >= 0 || s.CacheMiss >= 0 || entries != 0 || agents != 0;
        }

        private static string ReasonContextNote(IndicatorSnapshot data)
        {
            string note = data.ContextNote;
            if (data.Reasoning.Compressions.HasValue && !string.IsNullOrEmpty(note) &&
                (note.StartsWith("已记录压缩 ", StringComparison.Ordinal) || note.StartsWith("压缩 ", StringComparison.Ordinal)))
            {
                int end = note.IndexOf(" · ", StringComparison.Ordinal);
                if (end >= 0) return note.Substring(end + 3);
            }
            return note;
        }

        private static CardPlan ReasonPlan(Size available, float nativeScale, IndicatorSnapshot data, List<LegendEntry> entries,
            decimal total, IndicatorAgent[] observed)
        {
            if (available.Width <= 0 || available.Height <= 0 || !(nativeScale > 0)) return null;
            int width = (int)Math.Floor(available.Width / nativeScale);
            int height = (int)Math.Floor(available.Height / nativeScale);
            bool pending = !HasReading(data, entries.Count, observed.Length);
            if (!pending)
            {
                if (width >= 354)
                {
                    var full = FullReasonPlan(Math.Min(454, width), height, nativeScale, data, entries, total, observed);
                    if (full != null) return full;
                }
                if (width >= 254)
                {
                    var compact = CompactReasonPlan(Math.Min(400, width), height, nativeScale, data, entries, total, observed);
                    if (compact != null) return compact;
                }
            }
            // Keep the display's native type size whenever possible. Reduce the information first.
            foreach (ReasonView mode in pending ? new[] { ReasonView.Pending } : new[] { ReasonView.Brief, ReasonView.Minimum })
            {
                int minWidth = mode == ReasonView.Brief ? 228 : 204;
                int maxWidth = mode == ReasonView.Pending ? 374 : mode == ReasonView.Brief ? 364 : 316;
                int logicalWidth = Math.Max(minWidth, Math.Min(maxWidth, width));
                var reason = new ReasonCardPlan { View = mode, Agents = observed, LastIdentityTop = -1,
                    TurnTop = mode == ReasonView.Minimum ? 48 : 55 };
                string note = mode == ReasonView.Pending && string.IsNullOrWhiteSpace(data.Reasoning.Note) ? data.ContextNote : data.Reasoning.Note;
                reason.ReasonNoteLines = Math.Min(mode == ReasonView.Minimum ? 1 : 2, NoteLines(note, logicalWidth - 24));
                reason.ReasonNoteTop = reason.TurnTop + (mode == ReasonView.Brief ? 97 : mode == ReasonView.Pending ? 41 : 60);
                reason.ContextTop = reason.ReasonNoteTop + reason.ReasonNoteLines * 17 + 3;
                int cardHeight = mode == ReasonView.Pending ? reason.ContextTop + 9 : reason.ContextTop + 46;
                float scale = Math.Min(nativeScale, Math.Min(available.Width / (float)logicalWidth, available.Height / (float)cardHeight));
                if (mode == ReasonView.Brief && scale < nativeScale) continue;
                if (scale < Math.Max(.72f, nativeScale * .86f)) continue;
                return new CardPlan { Width = logicalWidth, Height = cardHeight, Scale = scale, EstimatedTotal = total,
                    Entries = entries.ToArray(), Reason = reason, CacheTop = reason.ContextTop + 19 };
            }
            return null;
        }

        private static CardPlan FullReasonPlan(int width, int height, float scale, IndicatorSnapshot data,
            List<LegendEntry> entries, decimal total, IndicatorAgent[] agents)
        {
            var r = data.Reasoning;
            var plan = new CardPlan { Scale = scale, Width = width, Columns = width >= 416 ? 2 : 1,
                EstimatedTotal = total, LegendRowHeight = 20 };
            var reason = plan.Reason = new ReasonCardPlan { View = ReasonView.Full, TurnTop = 67, Agents = agents,
                ContextNote = ReasonContextNote(data), LastIdentityTop = -1 };
            bool identity = !string.IsNullOrWhiteSpace(r.LastModel) || !string.IsNullOrWhiteSpace(r.LastEffort);
            if (identity) reason.LastIdentityTop = reason.TurnTop + 92;
            reason.ReasonNoteTop = reason.TurnTop + 115 + (identity ? 18 : 0);
            reason.ReasonNoteLines = NoteLines(r.Note, width - 32);
            reason.AgentTop = reason.ReasonNoteTop + 17 * reason.ReasonNoteLines + 4;
            plan.ContextNoteLines = NoteLines(reason.ContextNote, width - 32);
            plan.UsageNoteLines = NoteLines(data.UsageNote, width - 32);
            int fullRows = Math.Max(1, (entries.Count + plan.Columns - 1) / plan.Columns);
            for (int agentRows = Math.Min(3, agents.Length); agentRows >= Math.Min(1, agents.Length); agentRows--)
            {
                reason.AgentRows = agentRows;
                reason.ContextTop = reason.AgentTop + (agentRows == 0 ? 0 : 20 + 18 * agentRows) + 13;
                plan.LegendTop = reason.ContextTop + 103;
                int fixedHeight = plan.LegendTop + 17 * plan.ContextNoteLines + 123 + 17 * plan.UsageNoteLines;
                int rows = Math.Min(fullRows, (height - fixedHeight) / plan.LegendRowHeight);
                if (rows < Math.Min(fullRows, 2)) continue;
                plan.Entries = VisibleLegend(entries, rows * plan.Columns, out plan.DisplayedCategories);
                plan.NoteTop = plan.LegendTop + rows * plan.LegendRowHeight;
                plan.UsageTop = plan.NoteTop + plan.ContextNoteLines * 17 + 12;
                plan.CacheTop = plan.UsageTop + 58;
                plan.HitTop = plan.UsageTop + 87;
                plan.FooterTop = plan.UsageTop + 104;
                plan.Height = fixedHeight + rows * plan.LegendRowHeight;
                return plan;
            }
            return null;
        }

        private static LegendEntry[] VisibleLegend(List<LegendEntry> entries, int max, out int displayed)
        {
            if (entries.Count <= max) { displayed = entries.Count; return entries.ToArray(); }
            displayed = max - 1;
            var shown = entries.GetRange(0, displayed);
            decimal rest = 0;
            for (int i = displayed; i < entries.Count; i++) rest += entries[i].Tokens;
            shown.Add(new LegendEntry { Label = "其余 " + (entries.Count - displayed) + " 项", Tokens = rest,
                Color = Color.FromArgb(133, 142, 154) });
            return shown.ToArray();
        }

        private static CardPlan CompactReasonPlan(int width, int height, float scale, IndicatorSnapshot data,
            List<LegendEntry> entries, decimal total, IndicatorAgent[] agents)
        {
            var r = data.Reasoning;
            bool identity = width >= 294 && (!string.IsNullOrWhiteSpace(r.LastModel) || !string.IsNullOrWhiteSpace(r.LastEffort));
            var plan = new CardPlan { Scale = scale, Width = width, Entries = entries.ToArray(), EstimatedTotal = total };
            var reason = plan.Reason = new ReasonCardPlan { View = ReasonView.Compact, TurnTop = 56, Agents = agents,
                ReasonNoteLines = NoteLines(r.Note, width - 26), LastIdentityTop = -1 };
            for (int identityRows = identity ? 1 : 0; identityRows >= 0; identityRows--)
            {
                reason.LastIdentityTop = identityRows == 1 ? reason.TurnTop + 76 : -1;
                reason.ReasonNoteTop = reason.TurnTop + 96 + 17 * identityRows;
                reason.AgentTop = reason.ReasonNoteTop + 17 * reason.ReasonNoteLines + 3;
                for (int agentRows = Math.Min(2, agents.Length); agentRows >= 0; agentRows--)
                {
                    reason.AgentRows = agentRows;
                    reason.ContextTop = reason.AgentTop + (agentRows == 0 ? 0 : 19 + 17 * agentRows) + 10;
                    plan.UsageTop = reason.ContextTop + 91;
                    plan.CacheTop = plan.UsageTop + 55;
                    plan.HitTop = plan.CacheTop + 18;
                    plan.Height = plan.HitTop + 24;
                    if (plan.Height <= height) return plan;
                }
            }
            return null;
        }

        private static CardPlan Plan(Size available, float nativeScale, IndicatorSnapshot data, List<LegendEntry> entries)
        {
            const int legendTop = 114;
            if (available.Width <= 0 || available.Height <= 0) return null;
            float widthScale = Math.Min(nativeScale, available.Width / 234f);
            int initialWidth = Math.Min(CardWidth, (int)Math.Floor(available.Width / widthScale));
            int noteLines = NoteLines(data.ContextNote, initialWidth - 28) + NoteLines(data.UsageNote, initialWidth - 28);
            int minHeight = legendTop + 19 + noteLines * 17 + 119;
            float scale = Math.Min(widthScale, available.Height / (float)minHeight);
            if (scale < Math.Max(.7f, nativeScale * .76f)) return null;
            int width = Math.Min(CardWidth, (int)Math.Floor(available.Width / scale));
            int contextLines = NoteLines(data.ContextNote, width - 28), usageLines = NoteLines(data.UsageNote, width - 28);
            int fixedHeight = legendTop + (contextLines + usageLines) * 17 + 119;
            int columns = width >= 380 ? 2 : 1;
            int rowHeight = 19;
            decimal total = 0;
            foreach (var entry in entries)
            {
                total += entry.Tokens;
                if (columns == 2 && (entry.Label.Length > 6 || entry.Tokens >= 1000000m)) rowHeight = 32;
            }
            // A short area can still show a full-width row with separate token and share columns.
            if (available.Height / scale < fixedHeight + rowHeight) { columns = 1; rowHeight = 19; }
            int fullRows = Math.Max(1, (entries.Count + columns - 1) / columns);
            float fitAll = Math.Min(scale, available.Height / (float)(fixedHeight + fullRows * rowHeight));
            if (fitAll < scale && fitAll >= Math.Max(.78f, nativeScale * .88f))
            {
                scale = fitAll;
                width = Math.Min(CardWidth, (int)Math.Floor(available.Width / scale));
                contextLines = NoteLines(data.ContextNote, width - 28); usageLines = NoteLines(data.UsageNote, width - 28);
                fixedHeight = legendTop + (contextLines + usageLines) * 17 + 119;
            }
            int maxRows = Math.Max(1, (int)Math.Floor((available.Height / scale - fixedHeight + .001f) / rowHeight));
            int maxEntries = columns * maxRows;
            int displayed;
            var shown = VisibleLegend(entries, maxEntries, out displayed);
            int rows = Math.Max(1, (shown.Length + columns - 1) / columns);
            int note = legendTop + rows * rowHeight;
            int divider = note + contextLines * 17 + 3;
            return new CardPlan {
                Scale = scale, Width = width, Height = fixedHeight + rows * rowHeight, Columns = columns, LegendTop = legendTop,
                LegendRowHeight = rowHeight, EstimatedTotal = total,
                NoteTop = note, ContextNoteLines = contextLines, UsageNoteLines = usageLines,
                Divider = divider, UsageTop = divider + 7, CacheTop = divider + 62, HitTop = divider + 88,
                FooterTop = divider + 103, Entries = shown, DisplayedCategories = displayed
            };
        }
    }
}
