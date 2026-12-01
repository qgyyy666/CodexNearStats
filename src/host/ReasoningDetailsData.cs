using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace DesktopMonitor.Nearby
{
    // The view only receives display fields from the verified projection. Stable keys are
    // for navigation. They are never substituted for a missing label or measurement.
    internal sealed class ReasoningDetailRow
    {
        internal readonly string Key, Detail, TurnKey;
        internal readonly decimal? TrendValue;
        internal readonly ReadOnlyCollection<string> Cells;

        internal ReasoningDetailRow(string key, string[] cells, string detail = null,
                                    decimal? trendValue = null, string turnKey = null)
        {
            Key = key;
            Cells = Array.AsReadOnly(cells == null ? new string[0] : (string[])cells.Clone());
            Detail = detail;
            TrendValue = trendValue;
            TurnKey = turnKey;
        }
    }

    internal sealed class ReasoningDetailTable
    {
        internal static readonly ReasoningDetailTable Empty = new ReasoningDetailTable(null, null, null);
        internal readonly string Note;
        internal readonly ReadOnlyCollection<string> Columns;
        internal readonly ReadOnlyCollection<ReasoningDetailRow> Rows;

        internal ReasoningDetailTable(string note, string[] columns, IEnumerable<ReasoningDetailRow> rows)
        {
            Note = note ?? "";
            Columns = Array.AsReadOnly(columns == null ? new string[0] : (string[])columns.Clone());
            Rows = Array.AsReadOnly(rows == null ? new ReasoningDetailRow[0] : rows.Where(r => r != null).ToArray());
        }

        internal int FindRow(string key)
        {
            if (!String.IsNullOrEmpty(key))
                for (int i = 0; i < Rows.Count; i++)
                    if (String.Equals(Rows[i].Key, key, StringComparison.Ordinal)) return i;
            return -1;
        }
    }

    internal sealed class ReasoningDetailsScope
    {
        internal readonly string Key, Caption;
        private readonly Lazy<ReasoningDetailTable> overview, events, agents;
        internal ReasoningDetailTable Overview { get { return overview.Value; } }
        internal ReasoningDetailTable Events { get { return events.Value; } }
        internal ReasoningDetailTable Agents { get { return agents.Value; } }

        internal ReasoningDetailsScope(string key, string caption, ReasoningDetailTable overview,
                                      ReasoningDetailTable events, ReasoningDetailTable agents)
            : this(key, caption, () => overview, () => events, () => agents) { }

        internal ReasoningDetailsScope(string key, string caption, Func<ReasoningDetailTable> overview,
                                      Func<ReasoningDetailTable> events, Func<ReasoningDetailTable> agents)
        {
            Key = key;
            Caption = caption ?? "";
            this.overview = Deferred(overview);
            this.events = Deferred(events);
            this.agents = Deferred(agents);
        }

        private static Lazy<ReasoningDetailTable> Deferred(Func<ReasoningDetailTable> factory)
        {
            return new Lazy<ReasoningDetailTable>(() =>
                (factory == null ? null : factory()) ?? ReasoningDetailTable.Empty);
        }

        public override string ToString() { return Caption; }
    }

    internal sealed class ReasoningDetailsSnapshot
    {
        internal readonly string BindingKey, Coverage;
        internal readonly DateTime VerifiedUtc;
        internal readonly ReasoningDetailTable History;
        internal readonly ReasoningDetailsScope All;
        internal readonly ReadOnlyCollection<ReasoningDetailsScope> Turns;
        internal readonly ReadOnlyCollection<ReasoningArchiveOwner> ArchiveOwners;

        internal ReasoningDetailsSnapshot(string bindingKey, DateTime verifiedUtc, string coverage,
                                          ReasoningDetailTable history, ReasoningDetailsScope all,
                                          IEnumerable<ReasoningDetailsScope> turns,
                                          IEnumerable<ReasoningArchiveOwner> archiveOwners = null)
        {
            if (String.IsNullOrEmpty(bindingKey)) throw new ArgumentException("A verified binding is required.", "bindingKey");
            if (all == null) throw new ArgumentNullException("all");
            BindingKey = bindingKey;
            VerifiedUtc = verifiedUtc.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(verifiedUtc, DateTimeKind.Utc) : verifiedUtc.ToUniversalTime();
            Coverage = coverage ?? "";
            History = history ?? ReasoningDetailTable.Empty;
            All = all;
            Turns = Array.AsReadOnly(turns == null ? new ReasoningDetailsScope[0] : turns.Where(t => t != null).ToArray());
            ArchiveOwners = Array.AsReadOnly(archiveOwners == null ? new[] { new ReasoningArchiveOwner(bindingKey, "当前线程", true) } :
                archiveOwners.Where(a => a != null && !String.IsNullOrEmpty(a.Id)).ToArray());
        }
    }

    internal sealed class ReasoningArchiveOwner
    {
        internal readonly string Id, Caption;
        internal readonly bool Available;
        // An opaque marker for a single immutable source observation, never rendered.
        internal readonly object SourceVersion;
        internal ReasoningArchiveOwner(string id, string caption, bool available)
            : this(id, caption, available, null) { }
        internal ReasoningArchiveOwner(string id, string caption, bool available, object sourceVersion)
        {
            Id = id; Caption = caption ?? ""; Available = available;
            SourceVersion = sourceVersion ?? new object();
        }
        public override string ToString() { return Caption; }
    }
}
