using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DesktopMonitor.Nearby
{
    // This is an ordinary user-opened window. It never discovers a conversation, samples
    // another process, or assumes that its previous binding is still the foreground chat.
    internal sealed partial class ReasoningDetailsForm : Form
    {
        private enum Section { Overview, History, Events, Agents, Archive }
        private const int RowsPerPage = 24;
        private ReasoningDetailsSnapshot snapshot;
        private ReasoningDetailTable table;
        private Section section;
        private readonly Dictionary<string, ReasoningDetailsPosition> positions =
            new Dictionary<string, ReasoningDetailsPosition>(StringComparer.Ordinal);
        private readonly Queue<string> positionOrder = new Queue<string>();
        private ReasoningDetailsPosition position;
        private string scopeKey, shownKey, readoutKey;
        private int first, shown;
        private bool updatingPicker, viewingCodex, ready, closing, detailExpanded;
        private ReasoningArchivePage archivePage;
        private CancellationTokenSource archiveRequest;
        private object selectedArchiveVersion;
        private string archiveStatus = "";
        private Func<string, string, bool, long, CancellationToken, Task<ReasoningArchivePage>> archiveReader;

        internal Func<string, string, bool, long, CancellationToken, Task<ReasoningArchivePage>> ReadArchive
        {
            get { return archiveReader; }
            set {
                if (archiveReader == value) return;
                CancelArchive();
                archiveReader = value;
                archivePage = null;
                archiveStatus = "";
                archiveNumber.Value = 1;
                if (ready && section == Section.Archive) Render();
            }
        }

        internal ReasoningDetailsForm()
        {
            BuildControls();
            for (int i = 0; i < tabs.Length; i++) {
                Section target = (Section)i;
                tabs[i].Click += delegate { Navigate(target); };
            }
            scopePicker.SelectedIndexChanged += delegate {
                if (updatingPicker || scopePicker.SelectedIndex < 0) return;
                var item = scopePicker.SelectedItem as Choice;
                if (item == null || item.Key == scopeKey) return;
                Remember();
                scopeKey = item.Key;
                if (FindScope(scopeKey) == null) SyncScopes();
                Render();
            };
            scopePicker.DropDownClosed += delegate { if (!updatingPicker && !closing) SyncScopes(); };
            EventHandler archiveSourceChanged = delegate {
                if (!ready || updatingPicker) return;
                var owner = SelectedOwner();
                selectedArchiveVersion = owner == null ? null : owner.SourceVersion;
                CancelArchive();
                archivePage = null;
                archiveStatus = "";
                archiveNumber.Value = 1;
                Render();
            };
            archiveType.SelectedIndexChanged += archiveSourceChanged;
            archiveOwner.SelectedIndexChanged += archiveSourceChanged;
            archiveRead.Click += delegate { StartArchive((long)archiveNumber.Value - 1); };
            back.Click += delegate { ChangePage(-1); };
            forward.Click += delegate { ChangePage(1); };
            openTurn.Click += delegate { OpenTurn(); };
            expandRow.Click += delegate {
                detailExpanded = !detailExpanded;
                expandRow.Text = detailExpanded ? "收起字段" : "展开字段";
                expandRow.AccessibleName = expandRow.Text;
                PerformLayout();
            };
            grid.RowChosen += delegate { if (ready) UpdateReadout(); };
            grid.CellDoubleClick += delegate(object sender, DataGridViewCellEventArgs e) {
                if (e.RowIndex >= 0 && section == Section.History) OpenTurn();
            };
            grid.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Enter && section == Section.History && openTurn.Enabled) {
                    e.Handled = e.SuppressKeyPress = true;
                    OpenTurn();
                }
            };
            Activated += delegate { UpdateStamp(); };
            Deactivate += delegate { UpdateStamp(); };
            ready = true;
            ApplySystemTheme();
            Render();
        }

        internal void SetSnapshot(ReasoningDetailsSnapshot value)
        {
            if (closing || IsDisposed || ReferenceEquals(snapshot, value)) return;
            bool same = value != null && snapshot != null && value.BindingKey == snapshot.BindingKey;
            if (same && value.VerifiedUtc < snapshot.VerifiedUtc) return;
            if (same) {
                Remember();
            } else {
                CancelArchive();
                positions.Clear();
                positionOrder.Clear();
                detailExpanded = false;
                expandRow.Text = expandRow.AccessibleName = "展开字段";
                archivePage = null;
                archiveStatus = "";
                selectedArchiveVersion = null;
                archiveNumber.Value = 1;
                updatingPicker = true;
                try {
                    if (scopePicker.DroppedDown) scopePicker.DroppedDown = false;
                    if (archiveOwner.DroppedDown) archiveOwner.DroppedDown = false;
                    archiveOwner.Items.Clear();
                    archiveType.SelectedIndex = 0;
                } finally { updatingPicker = false; }
                section = Section.Overview;
                scopeKey = value == null ? null : value.All.Key;
                position = null;
                shownKey = readoutKey = null;
                readout.Clear();
            }
            snapshot = value;
            SyncScopes();
            SyncOwners();
            Render();
        }

        internal void SetPresence(bool currentlyViewingCodex)
        {
            if (viewingCodex == currentlyViewingCodex || closing) return;
            viewingCodex = currentlyViewingCodex;
            UpdateStamp();
        }

        private sealed class Choice
        {
            internal string Key, Caption;
            public override string ToString() { return Caption; }
        }

        private void SyncScopes()
        {
            if (updatingPicker || (scopePicker.DroppedDown && FindScope(scopeKey) != null)) return;
            updatingPicker = true;
            try {
                // An open dropdown may briefly contain a turn evicted by this snapshot.
                // Withdraw its old caption before offering the conversation-wide view.
                if (scopePicker.DroppedDown) scopePicker.DroppedDown = false;
                int count = snapshot == null ? 0 : snapshot.Turns.Count + 1;
                bool equal = scopePicker.Items.Count == count;
                int chosen = -1;
                for (int i = 0; i < count; i++) {
                    var item = i == 0 ? snapshot.All : snapshot.Turns[i - 1];
                    if (item.Key == scopeKey) chosen = i;
                    if (equal) {
                        var old = (Choice)scopePicker.Items[i];
                        equal = old.Key == item.Key && old.Caption == item.Caption;
                    }
                }
                if (!equal) {
                    scopePicker.BeginUpdate();
                    try {
                        scopePicker.Items.Clear();
                        for (int i = 0; i < count; i++) {
                            var item = i == 0 ? snapshot.All : snapshot.Turns[i - 1];
                            scopePicker.Items.Add(new Choice { Key = item.Key, Caption = item.Caption });
                        }
                    } finally { scopePicker.EndUpdate(); }
                }
                if (chosen < 0 && count > 0) { chosen = 0; scopeKey = snapshot.All.Key; }
                if (scopePicker.SelectedIndex != chosen) scopePicker.SelectedIndex = chosen;
            } finally { updatingPicker = false; }
        }

        private ReasoningDetailsScope FindScope(string key)
        {
            if (snapshot == null || String.IsNullOrEmpty(key)) return null;
            if (snapshot.All.Key == key) return snapshot.All;
            foreach (var turn in snapshot.Turns) if (turn.Key == key) return turn;
            return null;
        }

        private void SyncOwners()
        {
            var choices = snapshot == null ? null : snapshot.ArchiveOwners;
            int count = choices == null ? 0 : choices.Count;
            var old = archiveOwner.SelectedItem as ReasoningArchiveOwner;
            int chosen = -1;
            bool equal = archiveOwner.Items.Count == count;
            for (int i = 0; i < count; i++) {
                var item = choices[i];
                if (old != null && old.Id == item.Id) chosen = i;
                if (equal) {
                    var existing = (ReasoningArchiveOwner)archiveOwner.Items[i];
                    equal = existing.Id == item.Id && existing.Caption == item.Caption && existing.Available == item.Available;
                }
            }
            if (old != null && (chosen < 0 || !choices[chosen].Available ||
                !ReferenceEquals(selectedArchiveVersion, choices[chosen].SourceVersion))) {
                bool stale = archivePage != null || archiveRequest != null;
                CancelArchive();
                archivePage = null;
                archiveStatus = stale && chosen >= 0 && choices[chosen].Available ? "此线程的记录已更新，请重新读取历史页。" : "";
                archiveNumber.Value = 1;
            }
            int selected = chosen >= 0 ? chosen : count > 0 ? 0 : -1;
            selectedArchiveVersion = selected >= 0 ? choices[selected].SourceVersion : null;
            if (equal) return;
            updatingPicker = true;
            archiveOwner.BeginUpdate();
            try {
                archiveOwner.Items.Clear();
                if (choices != null) foreach (var item in choices) archiveOwner.Items.Add(item);
                archiveOwner.SelectedIndex = selected;
            } finally { archiveOwner.EndUpdate(); updatingPicker = false; }
        }

        private ReasoningArchiveOwner SelectedOwner()
        {
            var displayed = archiveOwner.SelectedItem as ReasoningArchiveOwner;
            if (snapshot != null && displayed != null)
                foreach (var owner in snapshot.ArchiveOwners) if (owner.Id == displayed.Id) return owner;
            return null;
        }

        private void UpdateStamp()
        {
            if (!ready) return;
            string value = snapshot == null ? "等待核实当前对话" :
                (viewingCodex && !ContainsFocus ? "最近核实" : "上次核实快照") + "   " +
                snapshot.VerifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            if (stamp.Text != value) stamp.Text = value;
        }

        private void Navigate(Section target)
        {
            if (section == target) return;
            Remember();
            if (section == Section.Archive && archiveRequest != null) {
                CancelArchive();
                archiveStatus = "";
            }
            section = target;
            Render();
        }

        private void Remember()
        {
            if (position != null) grid.Remember(position);
        }

        private ReasoningDetailTable CurrentTable()
        {
            if (snapshot == null) return ReasoningDetailTable.Empty;
            if (section == Section.History) return snapshot.History;
            if (section == Section.Archive) return archivePage == null ? ReasoningDetailTable.Empty : archivePage.Table;
            var scope = FindScope(scopeKey);
            if (scope == null) return ReasoningDetailTable.Empty;
            if (section == Section.Events) return scope.Events;
            if (section == Section.Agents) return scope.Agents;
            return scope.Overview;
        }

        private void Render()
        {
            if (!ready || closing) return;
            var next = CurrentTable() ?? ReasoningDetailTable.Empty;
            bool archive = section == Section.Archive;
            var owner = SelectedOwner();
            bool scopes = section == Section.Overview || section == Section.Events || section == Section.Agents;
            string key = ((int)section).ToString(CultureInfo.InvariantCulture) + "|" + (scopes ? scopeKey :
                archive && archivePage != null && owner != null ? owner.Id + "|" + archiveType.SelectedIndex + "|" + archivePage.Index : "");
            if (!positions.TryGetValue(key, out position)) {
                position = new ReasoningDetailsPosition();
                // Turn history is chronological; the recent-event projection puts the latest receipt first.
                if (section == Section.History)
                    position.Page = next.Rows.Count == 0 ? 0 : (next.Rows.Count - 1) / RowsPerPage;
                if (positionOrder.Count >= 512) positions.Remove(positionOrder.Dequeue());
                positionOrder.Enqueue(key);
                positions.Add(key, position);
            }
            int count = next.Rows.Count;
            int pages = count == 0 ? 0 : (count - 1) / RowsPerPage + 1;
            if (!archive && !ReferenceEquals(table, next) && key == shownKey && position.SelectedKey != null) {
                int anchor = next.FindRow(position.SelectedKey);
                if (anchor < 0) anchor = next.FindRow(position.TopKey);
                if (anchor >= 0) position.Page = anchor / RowsPerPage;
            }
            position.Page = Math.Max(0, Math.Min(position.Page, pages - 1));
            table = next;
            if (shownKey != key) readoutKey = null;
            shownKey = key;
            first = archive ? 0 : position.Page * RowsPerPage;
            shown = archive ? count : Math.Min(RowsPerPage, Math.Max(0, count - first));

            SuspendLayout();
            try {
                UpdateStamp();
                SetLabel(coverage, snapshot == null ? "" : snapshot.Coverage);
                scopeLabel.Text = archive ? "读取线程" : "查看范围";
                scopeLabel.Visible = scopes || archive;
                scopePicker.Visible = scopes;
                scopePicker.Enabled = snapshot != null;
                archiveOwner.Visible = archiveType.Visible = archiveNumber.Visible = archiveRead.Visible = archive;
                archiveOwner.Enabled = snapshot != null && archiveReader != null && archiveOwner.Items.Count > 0;
                archiveType.Enabled = archiveNumber.Enabled = archiveOwner.Enabled && owner != null && owner.Available;
                archiveRead.Enabled = archiveType.Enabled && archiveRequest == null;
                if (archive) {
                    decimal max = archivePage == null ? 1 : Math.Max(1, archivePage.Pages);
                    if (archiveNumber.Maximum != max) archiveNumber.Maximum = max;
                }
                string context = table.Note;
                if (archive && archiveStatus.Length > 0)
                    context = archiveStatus + (context.Length == 0 ? "" : Environment.NewLine + context);
                SetLabel(note, context);
                chart.Visible = section == Section.History && snapshot != null;
                bool hasRows = shown > 0 && table.Columns.Count > 0;
                grid.Visible = hasRows;
                blank.Visible = !hasRows;
                blank.Text = snapshot == null ? "在 Codex 打开目标对话后，助手会核实其统计快照。" :
                    archive && archiveRequest != null ? "正在读取所选历史页…" :
                    archive && archivePage == null ? (archiveReader == null ? "当前无法读取历史页" :
                        owner == null || !owner.Available ? "所选线程的历史来源尚待核实" : "选择线程、记录类型和页码，再点「读取本页」。") :
                    "这个范围暂无已观测记录";
                grid.Present(table, first, shown, position);
                openTurn.Visible = section == Section.History;
                if (archive) {
                    pager.Text = archivePage == null || archivePage.Pages == 0 ? "尚无历史页" :
                        String.Format(CultureInfo.CurrentCulture, "第 {0:N0} / {1:N0} 页   ·   本页 {2:N0} 条",
                            archivePage.Index + 1, archivePage.Pages, count);
                    back.Enabled = archiveRequest == null && archivePage != null && archivePage.Index > 0;
                    forward.Enabled = archiveRequest == null && archivePage != null && archivePage.Index < archivePage.Pages - 1;
                    back.Visible = forward.Visible = archivePage != null && archivePage.Pages > 1;
                } else {
                    pager.Text = pages <= 1 ? String.Format(CultureInfo.CurrentCulture, "共 {0:N0} 条记录", count) : String.Format(CultureInfo.CurrentCulture,
                        "第 {0:N0} / {1:N0} 页   ·   {2:N0}–{3:N0} / {4:N0} 条",
                        position.Page + 1, pages, first + 1, first + shown, count);
                    back.Enabled = position.Page > 0;
                    forward.Enabled = position.Page + 1 < pages;
                    back.Visible = forward.Visible = pages > 1;
                }
                UpdateNav();
                UpdateReadout();
            } finally { ResumeLayout(true); }
        }

        private void SetLabel(Label label, string value)
        {
            if (label.Text != value) {
                label.Text = value;
                tip.SetToolTip(label, value);
            }
        }

        private void ChangePage(int delta)
        {
            if (section == Section.Archive) {
                if (archivePage != null) StartArchive(archivePage.Index + delta);
                return;
            }
            if (position == null) return;
            int page = position.Page + delta;
            if (page < 0 || page > (table.Rows.Count - 1) / RowsPerPage) return;
            positions[shownKey] = new ReasoningDetailsPosition { Page = page, Horizontal = grid.HorizontalScrollingOffset };
            Render();
        }

        private void OpenTurn()
        {
            var row = grid.Chosen;
            if (section != Section.History || row == null || FindScope(row.TurnKey) == null) return;
            Remember();
            scopeKey = row.TurnKey;
            SyncScopes();
            section = Section.Overview;
            Render();
        }

        private void UpdateReadout()
        {
            var row = grid.Chosen;
            string next = grid.ChosenDetails();
            if (readout.Text != next) {
                bool retain = row != null && row.Key != null && row.Key == readoutKey;
                int start = retain ? readout.SelectionStart : 0;
                int length = retain ? readout.SelectionLength : 0;
                int firstChar = retain && readout.IsHandleCreated ? readout.GetCharIndexFromPosition(Point.Empty) : 0;
                readout.Text = next;
                if (retain && firstChar > 0) {
                    readout.Select(Math.Min(firstChar, next.Length), 0);
                    readout.ScrollToCaret();
                }
                start = Math.Min(start, next.Length);
                readout.Select(start, Math.Min(length, next.Length - start));
            }
            readoutKey = row == null ? null : row.Key;
            expandRow.Enabled = row != null;
            openTurn.Enabled = row != null && section == Section.History && FindScope(row.TurnKey) != null;
            chart.SetSeries(table, first, shown, readoutKey);
        }

        private void CancelArchive()
        {
            var previous = archiveRequest;
            archiveRequest = null;
            if (previous != null) previous.Cancel();
        }

        private async void StartArchive(long index)
        {
            var reader = archiveReader;
            var owner = SelectedOwner();
            if (reader == null || snapshot == null || owner == null || !owner.Available || section != Section.Archive || index < 0) return;
            if (archivePage != null && index >= Math.Max(1, archivePage.Pages)) return;
            CancelArchive();
            Remember();
            var request = new CancellationTokenSource();
            archiveRequest = request;
            string binding = snapshot.BindingKey;
            bool events = archiveType.SelectedIndex == 1;
            archiveStatus = String.Format(CultureInfo.CurrentCulture, "正在读取第 {0:N0} 页…", index + 1);
            Render();
            try {
                var result = await reader(binding, owner.Id, events, index, request.Token);
                if (!Accepts(request, binding, owner, events)) return;
                if (result == null || result.Table == null || result.Pages < 0 || result.Index < 0 ||
                    (result.Index != index && !(index >= result.Pages && result.Index == Math.Max(0, result.Pages - 1))) ||
                    (result.Pages != 0 && result.Index >= result.Pages) || (result.Pages == 0 && (index != 0 || result.Table.Rows.Count != 0)))
                    throw new InvalidOperationException("Unverified history page.");
                archivePage = result;
                archiveNumber.Maximum = Math.Max(1, result.Pages);
                archiveNumber.Value = result.Index + 1;
                archiveStatus = "";
            } catch (Exception error) {
                if (error is OutOfMemoryException) throw;
                if (!Accepts(request, binding, owner, events)) return;
                archiveStatus = String.Format(CultureInfo.CurrentCulture, "第 {0:N0} 页尚无法核实，可重新读取。", index + 1);
            } finally {
                bool current = ReferenceEquals(archiveRequest, request);
                if (current) archiveRequest = null;
                request.Dispose();
                if (current && !closing && !IsDisposed) Render();
            }
        }

        private bool Accepts(CancellationTokenSource request, string binding, ReasoningArchiveOwner original, bool events)
        {
            var owner = SelectedOwner();
            return !closing && !IsDisposed && !request.IsCancellationRequested && ReferenceEquals(archiveRequest, request) &&
                snapshot != null && snapshot.BindingKey == binding && owner != null && owner.Available && owner.Id == original.Id &&
                ReferenceEquals(owner.SourceVersion, original.SourceVersion) &&
                section == Section.Archive && (archiveType.SelectedIndex == 1) == events;
        }
    }
}
