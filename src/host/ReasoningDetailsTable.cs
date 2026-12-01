using System;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace DesktopMonitor.Nearby
{
    internal sealed class ReasoningDetailsColors
    {
        internal Color Background, Surface, Ink, Muted, Rule, Accent, Tint, SelectedText, Header;

        internal static ReasoningDetailsColors For(bool dark)
        {
            if (SystemInformation.HighContrast)
                return new ReasoningDetailsColors {
                    Background = SystemColors.Window, Surface = SystemColors.Window, Ink = SystemColors.WindowText,
                    Muted = SystemColors.WindowText, Rule = SystemColors.WindowText, Accent = SystemColors.Highlight,
                    Tint = SystemColors.Highlight, SelectedText = SystemColors.HighlightText, Header = SystemColors.Control
                };
            if (dark)
                return new ReasoningDetailsColors {
                    Background = Color.FromArgb(26, 31, 34), Surface = Color.FromArgb(33, 39, 43),
                    Ink = Color.FromArgb(238, 241, 240), Muted = Color.FromArgb(177, 189, 187),
                    Rule = Color.FromArgb(72, 85, 86), Accent = Color.FromArgb(111, 206, 182),
                    Tint = Color.FromArgb(43, 77, 70), SelectedText = Color.FromArgb(230, 251, 242),
                    Header = Color.FromArgb(40, 48, 51)
                };
            return new ReasoningDetailsColors {
                Background = Color.FromArgb(247, 248, 247), Surface = Color.White,
                Ink = Color.FromArgb(34, 47, 47), Muted = Color.FromArgb(81, 98, 99),
                Rule = Color.FromArgb(207, 217, 214), Accent = Color.FromArgb(22, 115, 94),
                Tint = Color.FromArgb(219, 239, 232), SelectedText = Color.FromArgb(20, 74, 61),
                Header = Color.FromArgb(237, 241, 239)
            };
        }
    }

    internal sealed class ReasoningDetailsPosition
    {
        internal int Page, Column, Horizontal, Top;
        internal string SelectedKey, TopKey;
    }

    internal sealed class ReasoningDetailsGrid : DataGridView
    {
        private ReasoningDetailTable table;
        private int first, shown;
        private int[] naturalWidths = new int[0];
        private int dpi = 96, lastWidth = -1;
        private bool filling, sizing;
        internal event EventHandler RowChosen;

        internal ReasoningDetailsGrid()
        {
            Name = "statisticsGrid";
            AccessibleName = "统计明细表";
            DoubleBuffered = true;
            BorderStyle = BorderStyle.None;
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            EnableHeadersVisualStyles = false;
            AllowUserToAddRows = AllowUserToDeleteRows = AllowUserToOrderColumns = AllowUserToResizeRows = false;
            ReadOnly = true;
            EditMode = DataGridViewEditMode.EditProgrammatically;
            RowHeadersVisible = MultiSelect = false;
            AutoGenerateColumns = false;
            SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable;
            // SelectionChanged can run before the DataGridView publishes its new CurrentCell.
            CurrentCellChanged += delegate { if (!filling && RowChosen != null) RowChosen(this, EventArgs.Empty); };
            SizeChanged += delegate { FitColumns(); };
            ColumnWidthChanged += delegate(object sender, DataGridViewColumnEventArgs e) {
                if (!sizing && !filling && e.Column.Index >= 0 && e.Column.Index < naturalWidths.Length)
                    naturalWidths[e.Column.Index] = e.Column.Width;
            };
        }

        internal void SetMetrics(int value)
        {
            if (dpi != value) { dpi = value; naturalWidths = new int[0]; lastWidth = -1; }
            ColumnHeadersHeight = D(33);
            RowTemplate.Height = D(32);
            foreach (DataGridViewRow row in Rows) row.Height = RowTemplate.Height;
            DefaultCellStyle.Padding = new Padding(D(7), 0, D(5), 0);
            ColumnHeadersDefaultCellStyle.Padding = DefaultCellStyle.Padding;
            if (table != null && table.Columns.Count == Columns.Count && naturalWidths.Length != Columns.Count)
                MeasureColumns();
        }

        internal void ApplyColors(ReasoningDetailsColors c)
        {
            BackgroundColor = c.Surface;
            GridColor = c.Rule;
            DefaultCellStyle.BackColor = c.Surface;
            DefaultCellStyle.ForeColor = c.Ink;
            DefaultCellStyle.SelectionBackColor = c.Tint;
            DefaultCellStyle.SelectionForeColor = c.SelectedText;
            ColumnHeadersDefaultCellStyle.BackColor = ColumnHeadersDefaultCellStyle.SelectionBackColor = c.Header;
            ColumnHeadersDefaultCellStyle.ForeColor = ColumnHeadersDefaultCellStyle.SelectionForeColor = c.Muted;
        }

        private int D(int n) { return (int)Math.Round(n * dpi / 96d); }

        internal ReasoningDetailRow Chosen
        {
            get {
                int i = CurrentCell == null ? -1 : CurrentCell.RowIndex;
                return table != null && i >= 0 && i < shown ? table.Rows[first + i] : null;
            }
        }

        internal void Remember(ReasoningDetailsPosition p)
        {
            if (table == null || shown == 0 || CurrentCell == null) return;
            p.Column = CurrentCell.ColumnIndex;
            p.SelectedKey = Chosen == null ? null : Chosen.Key;
            p.Top = Math.Max(0, FirstDisplayedScrollingRowIndex);
            p.TopKey = p.Top < shown ? table.Rows[first + p.Top].Key : null;
            p.Horizontal = HorizontalScrollingOffset;
        }

        internal void Present(ReasoningDetailTable next, int offset, int count, ReasoningDetailsPosition p)
        {
            if (ReferenceEquals(table, next) && first == offset && shown == count) return;
            bool sameColumns = Columns.Count == next.Columns.Count;
            for (int i = 0; sameColumns && i < Columns.Count; i++)
                sameColumns = Columns[i].HeaderText == (next.Columns[i] ?? "");
            filling = true;
            try {
                table = next;
                first = offset;
                shown = next.Columns.Count == 0 ? 0 : count;
                if (!sameColumns) {
                    Rows.Clear();
                    Columns.Clear();
                    foreach (string label in next.Columns) {
                        var c = new DataGridViewTextBoxColumn {
                            HeaderText = label ?? "", SortMode = DataGridViewColumnSortMode.NotSortable,
                            MinimumWidth = D(40), ReadOnly = true
                        };
                        if (IsNumericColumn(label)) {
                            c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                            c.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
                        }
                        Columns.Add(c);
                    }
                    if (Columns.Count > 1) Columns[0].Frozen = true;
                }
                if (Rows.Count != shown) RowCount = shown;
                for (int i = 0; i < shown; i++) {
                    var values = next.Rows[offset + i].Cells;
                    for (int j = 0; j < Columns.Count; j++) {
                        string value = j < values.Count && !String.IsNullOrWhiteSpace(values[j]) ? values[j] : "—";
                        var cell = Rows[i].Cells[j];
                        if (!Object.Equals(cell.Value, value)) cell.Value = value;
                    }
                }
                if (!sameColumns || naturalWidths.Length != Columns.Count) MeasureColumns();
                if (shown == 0) { CurrentCell = null; ClearSelection(); return; }
                int selected = InView(p.SelectedKey);
                if (selected < 0) selected = 0;
                int column = Math.Max(0, Math.Min(p.Column, Columns.Count - 1));
                if (CurrentCell != Rows[selected].Cells[column]) CurrentCell = Rows[selected].Cells[column];
                int top = InView(p.TopKey);
                if (top < 0) top = Math.Max(0, Math.Min(p.Top, shown - 1));
                if (IsHandleCreated && DisplayedRowCount(false) > 0 && FirstDisplayedScrollingRowIndex != top)
                    FirstDisplayedScrollingRowIndex = top;
                if (IsHandleCreated && HorizontalScrollingOffset != p.Horizontal)
                    HorizontalScrollingOffset = Math.Max(0, p.Horizontal);
            } finally { filling = false; }
        }

        private int InView(string key)
        {
            if (!String.IsNullOrEmpty(key))
                for (int i = 0; i < shown; i++)
                    if (table.Rows[first + i].Key == key) return i;
            return -1;
        }

        private void MeasureColumns()
        {
            naturalWidths = new int[Columns.Count];
            for (int j = 0; j < naturalWidths.Length; j++) {
                int width = TextWidth(Columns[j].HeaderText);
                for (int i = 0; i < Math.Min(shown, 32); i++)
                    width = Math.Max(width, TextWidth(Convert.ToString(Rows[i].Cells[j].Value, CultureInfo.CurrentCulture)));
                naturalWidths[j] = Math.Min(D(j == 0 ? 198 : 310), Math.Max(D(66), width + D(24)));
            }
            lastWidth = -1;
            FitColumns();
        }

        private int TextWidth(string s)
        {
            return TextRenderer.MeasureText(s ?? "", Font, new Size(D(360), D(40)),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width;
        }

        private static bool IsNumericColumn(string name)
        {
            name = name ?? "";
            return name.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0 || name.Contains("占比") ||
                name.Contains("次数") || name.Contains("命中率") || name.Contains("已回报请求") ||
                name.Contains("有回执的请求") || name.Contains("用时");
        }

        private void FitColumns()
        {
            if (sizing || Columns.Count == 0 || naturalWidths.Length != Columns.Count || ClientSize.Width < 1) return;
            int available = Math.Max(1, ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2);
            if (lastWidth == available) return;
            int total = 0;
            foreach (int width in naturalWidths) total += width;
            int spare = Math.Max(0, available - total);
            string last = Columns[Columns.Count - 1].HeaderText ?? "";
            bool narrative = last.Contains("证据") || last.Contains("说明") || last.Contains("来源") || last.Contains("口径");
            lastWidth = available;
            sizing = true;
            try {
                for (int i = 0; i < Columns.Count; i++) {
                    int extra = i == Columns.Count - 1 ? spare : narrative || total <= 0 ? 0 :
                        (int)((long)spare * naturalWidths[i] / total);
                    int width = Math.Max(Columns[i].MinimumWidth, naturalWidths[i] + extra);
                    if (Columns[i].Width != width) Columns[i].Width = width;
                    spare -= extra; total -= naturalWidths[i];
                }
            } finally { sizing = false; }
        }

        internal string ChosenDetails()
        {
            var row = Chosen;
            if (row == null) return "";
            var result = new StringBuilder();
            if (!String.IsNullOrWhiteSpace(row.Detail)) {
                // A native multiline EDIT accepts CRLF; the projection may use LF.
                string lines = row.Detail.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
                result.AppendLine(lines.Replace("\n", Environment.NewLine));
            }
            for (int i = 0; i < table.Columns.Count; i++) {
                if (result.Length > 0 && result[result.Length - 1] != '\n') result.AppendLine();
                result.Append(table.Columns[i]).Append("　");
                result.Append(i < row.Cells.Count && !String.IsNullOrWhiteSpace(row.Cells[i]) ? row.Cells[i] : "—");
            }
            return result.ToString().TrimEnd();
        }
    }

    // Each bar is one displayed root conversation turn. Null and zero get distinct
    // marks, and the chart never draws a line across missing observations.
    internal sealed class ReasoningDetailsTrend : Control
    {
        private ReasoningDetailTable table;
        private int first, shown;
        private string selected;
        private ReasoningDetailsColors colors = ReasoningDetailsColors.For(false);
        internal ReasoningDetailsTrend()
        {
            Name = "turnTrend";
            AccessibleRole = AccessibleRole.Graphic;
            AccessibleName = "本线程各轮推理 token 的趋势，数值见下方表格";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal void SetSeries(ReasoningDetailTable data, int start, int count, string key)
        {
            if (ReferenceEquals(table, data) && first == start && shown == count && selected == key) return;
            table = data; first = start; shown = count; selected = key;
            Invalidate();
        }

        internal void ApplyColors(ReasoningDetailsColors value) { colors = value; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.Clear(colors.Surface);
            float unit = g.DpiX / 96f;
            int inset = (int)(10 * unit), line = Font.Height + (int)(3 * unit);
            var title = new Rectangle(inset, (int)(3 * unit), Width - 2 * inset, line);
            var flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g, "本线程每轮推理 token", Font, title, colors.Ink, flags);
            decimal max = 0;
            bool any = false;
            for (int i = 0; table != null && i < shown; i++) {
                decimal? v = table.Rows[first + i].TrendValue;
                if (v.HasValue && v.Value >= 0) { any = true; max = Math.Max(max, v.Value); }
            }
            if (!any) {
                TextRenderer.DrawText(g, "这页尚无可核实的推理 token 读数", Font, ClientRectangle, colors.Muted,
                    flags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            string upper = max.ToString("N0", CultureInfo.CurrentCulture);
            int markWidth = TextRenderer.MeasureText(g, upper, Font).Width + inset;
            int left = inset + markWidth, right = Width - inset;
            int top = title.Bottom + (int)(4 * unit), bottom = Height - line - (int)(4 * unit);
            if (right <= left || bottom <= top) return;
            using (var rule = new Pen(colors.Rule))
            using (var missing = new Pen(colors.Muted, Math.Max(1f, unit)))
            using (var normal = new SolidBrush(colors.Accent))
            using (var focus = new SolidBrush(colors.Ink)) {
                g.DrawLine(rule, left, top, right, top);
                g.DrawLine(rule, left, bottom, right, bottom);
                int axisTop = max == 0 ? bottom - line / 2 : Math.Max(title.Bottom, top - line / 2);
                TextRenderer.DrawText(g, upper, Font, new Rectangle(0, axisTop, left - (int)(4 * unit), line),
                    colors.Muted, flags | TextFormatFlags.Right);
                if (max > 0)
                    TextRenderer.DrawText(g, "0", Font, new Rectangle(0, bottom - line / 2, left - (int)(4 * unit), line),
                        colors.Muted, flags | TextFormatFlags.Right);
                float step = (right - left) / (float)shown;
                float bar = Math.Max(1f, Math.Min(step * .61f, 32f * unit));
                for (int i = 0; i < shown; i++) {
                    var row = table.Rows[first + i];
                    decimal? value = row.TrendValue;
                    float x = left + step * (i + .5f);
                    if (!value.HasValue || value.Value < 0) {
                        g.DrawLine(missing, x - 3 * unit, bottom - 3 * unit, x + 3 * unit, bottom + 3 * unit);
                        g.DrawLine(missing, x - 3 * unit, bottom + 3 * unit, x + 3 * unit, bottom - 3 * unit);
                    } else {
                        float h = max > 0 ? (float)(value.Value / max) * (bottom - top) : 0;
                        g.FillRectangle(row.Key == selected ? focus : normal, x - bar / 2, bottom - Math.Max(unit, h), bar, Math.Max(unit, h));
                    }
                }
            }
            var firstCells = table.Rows[first].Cells; var lastCells = table.Rows[first + shown - 1].Cells;
            string a = firstCells.Count == 0 ? "" : firstCells[0], b = lastCells.Count == 0 ? "" : lastCells[0];
            string range = a + (a == b ? "" : " → " + b) + "     × 缺少读数";
            TextRenderer.DrawText(g, range, Font, new Rectangle(left - (int)(3 * unit), bottom + 1, right-left, line),
                colors.Muted, flags);
        }
    }
}
