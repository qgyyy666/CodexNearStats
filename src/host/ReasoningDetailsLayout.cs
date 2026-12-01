using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DesktopMonitor.Nearby
{
    internal sealed partial class ReasoningDetailsForm
    {
        private readonly Label heading = NewLabel("heading", "推理统计"), stamp = NewLabel("verification", ""),
            coverage = NewLabel("coverage", ""), scopeLabel = NewLabel("scopeLabel", "查看范围"),
            note = NewLabel("tableNote", ""), blank = NewLabel("emptyMessage", ""), pager = NewLabel("pageInfo", ""),
            rowLabel = NewLabel("rowLabel", "所选记录");
        private readonly ComboBox scopePicker = Picker("scopePicker", "选择对话或轮次"),
            archiveOwner = Picker("archiveOwner", "选择历史记录所属线程"),
            archiveType = Picker("archiveType", "选择历史记录类型");
        private readonly NumericUpDown archiveNumber = new NumericUpDown {
            Name = "archiveNumber", AccessibleName = "完整历史页码", Minimum = 1, Maximum = 1,
            Value = 1, DecimalPlaces = 0, ThousandsSeparator = true, TextAlign = HorizontalAlignment.Right
        };
        private readonly Button archiveRead = MakeButton("archiveRead", "读取本页"),
            expandRow = MakeButton("expandRow", "展开字段"),
            openTurn = MakeButton("openTurn", "查看本轮"), back = MakeButton("previousPage", "上一页"),
            forward = MakeButton("nextPage", "下一页");
        private readonly Button[] tabs = {
            MakeButton("tabOverview", "统计概览"), MakeButton("tabHistory", "轮次趋势"),
            MakeButton("tabEvents", "请求与用量"), MakeButton("tabAgents", "智能体"),
            MakeButton("tabArchive", "完整历史")
        };
        private readonly ReasoningDetailsGrid grid = new ReasoningDetailsGrid();
        private readonly ReasoningDetailsTrend chart = new ReasoningDetailsTrend();
        private readonly TextBox readout = new TextBox {
            Name = "selectedRecord", AccessibleName = "所选记录的完整字段和证据", ReadOnly = true,
            BorderStyle = BorderStyle.None, Multiline = true, WordWrap = true, ScrollBars = ScrollBars.Vertical,
            HideSelection = false, TabStop = true
        };
        private readonly Panel navRule = new Panel { TabStop = false }, rowRule = new Panel { TabStop = false };
        private readonly ToolTip tip = new ToolTip { AutoPopDelay = 28000 };
        private readonly Font baseFont = new Font("Microsoft YaHei UI", 9.5f),
            titleFont = new Font("Microsoft YaHei UI", 18f, FontStyle.Bold),
            labelFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        private ReasoningDetailsColors colors;
        private int dpi = 96;
        private bool layingOut;

        private static Label NewLabel(string name, string text)
        {
            return new Label { Name = name, Text = text, AutoEllipsis = true, UseMnemonic = false,
                TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        }

        private static ComboBox Picker(string name, string accessibleName)
        {
            return new ComboBox { Name = name, AccessibleName = accessibleName, DropDownStyle = ComboBoxStyle.DropDownList,
                IntegralHeight = false, FlatStyle = FlatStyle.Flat, MaxDropDownItems = 14, DrawMode = DrawMode.OwnerDrawFixed };
        }

        private static Button MakeButton(string name, string text)
        {
            return new Button { Name = name, AccessibleName = text, Text = text, FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false, Cursor = Cursors.Hand, UseMnemonic = false, Margin = Padding.Empty };
        }

        private void BuildControls()
        {
            SuspendLayout();
            Name = "reasoningDetails";
            Text = "推理统计 · Codex 输入区统计";
            AutoScaleMode = AutoScaleMode.None;
            Font = baseFont;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            FormBorderStyle = FormBorderStyle.Sizable;
            ClientSize = new Size(1050, 730);
            heading.Font = titleFont;
            scopeLabel.Font = rowLabel.Font = labelFont;
            stamp.TextAlign = ContentAlignment.MiddleRight;
            blank.TextAlign = ContentAlignment.MiddleCenter;
            archiveType.Items.AddRange(new object[] { "对话轮次", "请求与用量事件" });
            archiveType.SelectedIndex = 0;
            scopePicker.DrawItem += DrawChoice;
            archiveOwner.DrawItem += DrawChoice;
            archiveType.DrawItem += DrawChoice;
            Controls.AddRange(new Control[] { heading, stamp, coverage, navRule, scopeLabel, scopePicker, archiveOwner, archiveType,
                archiveNumber, archiveRead, note, chart, grid, blank, rowRule, rowLabel, expandRow, readout, openTurn, pager, back, forward });
            for (int i = 0; i < tabs.Length; i++) { Controls.Add(tabs[i]); tabs[i].TabIndex = i; }
            scopePicker.TabIndex = archiveOwner.TabIndex = 5; archiveType.TabIndex = 6;
            archiveNumber.TabIndex = 7; archiveRead.TabIndex = 8; grid.TabIndex = 9; expandRow.TabIndex = 10; readout.TabIndex = 11;
            openTurn.TabIndex = 12; back.TabIndex = 13; forward.TabIndex = 14;
            ResumeLayout(false);
        }

        private void DrawChoice(object sender, DrawItemEventArgs e)
        {
            var box = (ComboBox)sender;
            if (colors == null) { e.DrawBackground(); return; }
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var brush = new SolidBrush(selected ? colors.Tint : colors.Surface)) e.Graphics.FillRectangle(brush, e.Bounds);
            if (e.Index >= 0 && e.Index < box.Items.Count) {
                var area = e.Bounds;
                area.Inflate(-D(5), 0);
                TextRenderer.DrawText(e.Graphics, box.Items[e.Index].ToString(), box.Font, area,
                    selected ? colors.SelectedText : colors.Ink, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            e.DrawFocusRectangle();
        }

        private void ApplySystemTheme()
        {
            bool dark = false;
            try {
                object light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                dark = light is int && (int)light == 0;
            } catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            ApplyTheme(dark);
        }

        // Only the application's own caption and controls are recolored.
        private void ApplyTheme(bool dark)
        {
            colors = ReasoningDetailsColors.For(dark);
            BackColor = colors.Background;
            ForeColor = colors.Ink;
            heading.ForeColor = colors.Ink;
            foreach (var label in new[] { coverage, stamp, pager, note, blank }) label.ForeColor = colors.Muted;
            scopeLabel.ForeColor = rowLabel.ForeColor = colors.Ink;
            navRule.BackColor = rowRule.BackColor = colors.Rule;
            scopePicker.BackColor = archiveOwner.BackColor = archiveType.BackColor = archiveNumber.BackColor = readout.BackColor = blank.BackColor = colors.Surface;
            scopePicker.ForeColor = archiveOwner.ForeColor = archiveType.ForeColor = archiveNumber.ForeColor = readout.ForeColor = colors.Ink;
            grid.ApplyColors(colors);
            chart.ApplyColors(colors);
            foreach (var b in new[] { back, forward, openTurn, archiveRead }) {
                b.BackColor = colors.Surface; b.ForeColor = colors.Ink;
                b.FlatAppearance.BorderColor = colors.Rule; b.FlatAppearance.MouseOverBackColor = colors.Tint;
            }
            expandRow.BackColor = colors.Background; expandRow.ForeColor = colors.Accent; expandRow.FlatAppearance.BorderSize = 0;
            expandRow.FlatAppearance.MouseOverBackColor = colors.Tint;
            UpdateNav();
            if (IsHandleCreated) {
                int value = dark && !SystemInformation.HighContrast ? 1 : 0;
                try { DwmSetWindowAttribute(Handle, 20, ref value, sizeof(int)); }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            }
        }

        private void UpdateNav()
        {
            if (colors == null) return;
            for (int i = 0; i < tabs.Length; i++) {
                bool active = (int)section == i;
                var b = tabs[i];
                b.BackColor = active ? colors.Tint : colors.Background;
                b.ForeColor = active ? colors.SelectedText : colors.Muted;
                b.Font = active ? labelFont : baseFont;
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = colors.Tint;
                b.AccessibleDescription = active ? "当前页面" : "";
            }
        }

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr handle);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
        [StructLayout(LayoutKind.Sequential)] private struct WindowRect { internal int Left, Top, Right, Bottom; }

        protected override void OnLoad(EventArgs e)
        {
            int actual = 96;
            try { actual = (int)GetDpiForWindow(Handle); }
            catch (EntryPointNotFoundException) { using (var g = CreateGraphics()) actual = (int)Math.Round(g.DpiX); }
            SetDpi(actual);
            var screen = Screen.FromHandle(Handle).WorkingArea;
            Size = new Size(Math.Min(D(1100), Math.Max(MinimumSize.Width, screen.Width - D(32))),
                Math.Min(D(776), Math.Max(MinimumSize.Height, screen.Height - D(32))));
            Location = new Point(screen.Left + (screen.Width - Width) / 2, screen.Top + (screen.Height - Height) / 2);
            ApplySystemTheme();
            base.OnLoad(e);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Render();
            PerformLayout();
        }

        protected override void WndProc(ref Message m)
        {
            const int DpiChanged = 0x02E0, ThemeChanged = 0x031a, SettingChanged = 0x001a;
            if (m.Msg == DpiChanged && ready && m.LParam != IntPtr.Zero) {
                int newDpi = (int)(m.WParam.ToInt64() & 0xffff);
                var bounds = (WindowRect)Marshal.PtrToStructure(m.LParam, typeof(WindowRect));
                base.WndProc(ref m);
                SetDpi(newDpi);
                if (bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
                    Bounds = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                return;
            }
            base.WndProc(ref m);
            if ((m.Msg == ThemeChanged || m.Msg == SettingChanged) && ready && !closing) ApplySystemTheme();
        }

        private int D(int value) { return (int)Math.Round(value * dpi / 96d); }

        private void SetDpi(int value)
        {
            dpi = value >= 72 && value <= 768 ? value : 96;
            grid.SetMetrics(dpi);
            int h = Math.Max(D(25), Font.Height + D(5));
            scopePicker.ItemHeight = archiveOwner.ItemHeight = archiveType.ItemHeight = h;
            scopePicker.DropDownHeight = archiveOwner.DropDownHeight = archiveType.DropDownHeight = 12 * h;
            var area = Screen.FromHandle(Handle).WorkingArea;
            MinimumSize = new Size(Math.Min(D(574), Math.Max(1, area.Width - D(12))),
                Math.Min(D(448), Math.Max(1, area.Height - D(10))));
            PerformLayout();
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            if (!ready || layingOut || closing) return;
            layingOut = true;
            try { Arrange(); } finally { layingOut = false; }
        }

        private void Arrange()
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            bool narrow = w < D(690), shortWindow = h < D(570);
            int margin = D(narrow ? 12 : 20), area = Math.Max(1, w - 2 * margin);
            int y = D(shortWindow ? 5 : 10), line = Math.Max(D(20), Font.Height + D(3));
            int headingH = Math.Max(D(34), heading.Font.Height + D(2));
            bool stackStamp = area < D(450);
            heading.SetBounds(margin, y, stackStamp ? area : D(158), headingH);
            if (stackStamp) { y += headingH; stamp.TextAlign = ContentAlignment.MiddleLeft; stamp.SetBounds(margin, y, area, line); y += line; }
            else { stamp.TextAlign = ContentAlignment.MiddleRight; stamp.SetBounds(margin + D(160), y, Math.Max(1, area - D(160)), headingH); y += headingH; }
            int coverageH = coverage.Text.Length == 0 ? 0 : LabelHeight(coverage, area, shortWindow ? 1 : 2, line);
            coverage.SetBounds(margin, y, area, coverageH);
            y += coverageH + D(shortWindow ? 2 : 7);
            int navH = Math.Max(D(32), Font.Height + D(9)), x = margin;
            int[] desired = { 98, 98, 114, 86, 100 };
            for (int i = 0; i < tabs.Length; i++) {
                int width = Math.Min(D(desired[i]), (int)Math.Floor(area * desired[i] / 496d));
                tabs[i].SetBounds(x, y, width, navH);
                x += width;
            }
            y += navH + D(2);
            navRule.SetBounds(margin, y, area, Math.Max(1, D(1)));
            y += D(shortWindow ? 5 : 10);

            bool archive = section == Section.Archive;
            if (section != Section.History) {
                // A native DropDownList can enforce a height larger than PreferredHeight
                // after its owner-drawn items are rescaled on a new monitor.
                int pickerH = Math.Max(scopePicker.Height, Math.Max(archiveOwner.Height, archiveType.Height));
                int selectorH = Math.Max(D(32), Math.Max(pickerH, archiveNumber.PreferredHeight) + D(3));
                int labelW = D(80);
                scopeLabel.SetBounds(margin, y, labelW, selectorH);
                int sx = margin + labelW, sw = area - labelW;
                if (archive) {
                    int bW = D(98), nW = D(narrow ? 57 : 74), gap = D(7);
                    int ownerWidth = Math.Min(D(260), Math.Max(D(93), sw / 2 - D(80)));
                    archiveOwner.SetBounds(sx, y + (selectorH - archiveOwner.Height) / 2,
                        narrow ? Math.Min(sw, D(440)) : ownerWidth, archiveOwner.Height);
                    if (narrow) y += selectorH + D(3);
                    else { sx += ownerWidth + gap; sw -= ownerWidth + gap; }
                    int pickerWidth = Math.Min(D(190), Math.Max(D(90), sw - bW - nW - gap * 2));
                    archiveType.SetBounds(sx, y + (selectorH - archiveType.Height) / 2, pickerWidth, archiveType.Height);
                    sx += pickerWidth + gap;
                    archiveNumber.SetBounds(sx, y + (selectorH - archiveNumber.PreferredHeight) / 2, nW, archiveNumber.PreferredHeight);
                    archiveRead.SetBounds(sx + nW + gap, y, bW, selectorH);
                } else {
                    scopePicker.SetBounds(sx, y + (selectorH - scopePicker.Height) / 2,
                        Math.Max(1, Math.Min(sw, D(640))), scopePicker.Height);
                }
                y += selectorH + D(shortWindow ? 3 : 6);
            }
            int nh = note.Text.Length == 0 ? 0 : LabelHeight(note, area, shortWindow ? 1 : 3, line);
            note.SetBounds(margin, y, area, nh);
            y += nh + (nh == 0 ? 0 : D(5));
            int footer = Math.Max(D(32), Font.Height + D(10)), bottom = h - D(shortWindow ? 6 : 12) - footer;
            int available = Math.Max(1, bottom - y);
            int chartH = chart.Visible ? Math.Min(D(shortWindow ? 90 : 130), Math.Max(D(38), available / 3)) : 0;
            chart.SetBounds(margin, y, area, chartH);
            y += chartH > 0 ? chartH + D(5) : 0;
            int detailH = detailExpanded ? Math.Max(D(35), (bottom - y) / 2) :
                Math.Min(D(shortWindow ? 55 : 99), Math.Max(D(31), (bottom - y) / 4));
            int detailHeader = Math.Max(line, Font.Height + D(5)), expandW = D(93);
            int ruleY = bottom - D(6) - detailH - detailHeader - D(3);
            int gridH = Math.Max(1, ruleY - D(6) - y);
            grid.SetBounds(margin, y, area, gridH);
            blank.SetBounds(margin, y, area, gridH);
            rowRule.SetBounds(margin, ruleY, area, Math.Max(1, D(1)));
            rowLabel.SetBounds(margin, ruleY + D(2), area - expandW - D(2), detailHeader);
            expandRow.SetBounds(w-margin-expandW, ruleY + D(2), expandW, detailHeader);
            readout.SetBounds(margin, ruleY + detailHeader + D(3), area, detailH);
            int buttonW = D(82), gapB = D(7);
            forward.SetBounds(w - margin - buttonW, bottom, buttonW, footer);
            back.SetBounds(forward.Left - gapB - buttonW, bottom, buttonW, footer);
            int nextX = back.Visible ? back.Left - gapB : w - margin;
            openTurn.SetBounds(nextX - D(98), bottom, D(98), footer);
            pager.SetBounds(margin, bottom, Math.Max(1, (openTurn.Visible ? openTurn.Left - gapB : nextX) - margin), footer);
        }

        private static int LabelHeight(Label label, int width, int maxLines, int lineHeight)
        {
            Size size = TextRenderer.MeasureText(label.Text, label.Font, new Size(Math.Max(1, width), Int32.MaxValue),
                TextFormatFlags.TextBoxControl | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return Math.Max(lineHeight, Math.Min(maxLines * lineHeight, size.Height + 2));
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (!e.Cancel) { closing = true; CancelArchive(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed) {
                closing = true;
                CancelArchive();
                tip.Dispose();
            }
            base.Dispose(disposing);
            if (disposing) { baseFont.Dispose(); titleFont.Dispose(); labelFont.Dispose(); }
        }
    }
}
