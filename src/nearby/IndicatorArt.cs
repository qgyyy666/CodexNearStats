using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;

namespace DesktopMonitor.Nearby
{
    internal sealed class IndicatorPalette
    {
        internal Color Background, Border, Foreground, Secondary, Track, Context, Cache, Icon;

        internal static IndicatorPalette Create(bool dark)
        {
            return dark ? new IndicatorPalette {
                Background = Color.FromArgb(38, 40, 43), Border = Color.FromArgb(83, 87, 92), Foreground = Color.FromArgb(245, 246, 247),
                Secondary = Color.FromArgb(184, 190, 197), Track = Color.FromArgb(65, 71, 77), Context = Color.FromArgb(102, 193, 177),
                Cache = Color.FromArgb(139, 170, 231), Icon = Color.FromArgb(184, 191, 199)
            } : new IndicatorPalette {
                Background = Color.FromArgb(253, 253, 252), Border = Color.FromArgb(208, 211, 214), Foreground = Color.FromArgb(37, 41, 44),
                Secondary = Color.FromArgb(86, 94, 101), Track = Color.FromArgb(225, 229, 231), Context = Color.FromArgb(37, 121, 107),
                Cache = Color.FromArgb(77, 108, 168), Icon = Color.FromArgb(89, 98, 105)
            };
        }
    }

    internal static class IndicatorArt
    {
        private static readonly CultureInfo Numbers = CultureInfo.InvariantCulture;

        private static GraphicsPath Rounded(float x, float y, float w, float h, float radius)
        {
            var path = new GraphicsPath();
            if (w <= 0 || h <= 0) return path;
            float d = Math.Min(2 * radius, Math.Min(w, h));
            if (d <= 0) { path.AddRectangle(new RectangleF(x, y, w, h)); return path; }
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void Fill(Graphics g, Color color, float x, float y, float w, float h, float radius)
        {
            if (w <= 0 || h <= 0) return;
            using (var brush = new SolidBrush(color))
            using (var shape = Rounded(x, y, w, h, radius)) g.FillPath(brush, shape);
        }

        internal static void DrawIcon(Graphics g, Size px, bool dark, bool open)
        {
            Configure(g, px.Width / 16f);
            var c = IndicatorPalette.Create(dark);
            if (open) Fill(g, Color.FromArgb(dark ? 40 : 24, c.Icon), .5f, .5f, 15, 15, 4);
            var ink = open ? c.Context : c.Icon;
            Fill(g, ink, 2.5f, 8.5f, 2.5f, 4.5f, .9f);
            Fill(g, ink, 6.75f, 5.5f, 2.5f, 7.5f, .9f);
            Fill(g, ink, 11f, 2.5f, 2.5f, 10.5f, .9f);
        }

        private static void Configure(Graphics g, float scale)
        {
            g.Clear(Color.Transparent);
            g.PageUnit = GraphicsUnit.Pixel;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.ScaleTransform(scale, scale);
        }

        internal static string Count(long? value)
        {
            return value >= 0 ? value.Value.ToString("N0", Numbers) : "—";
        }

        internal static string Percent(decimal? fraction, int places)
        {
            return fraction.HasValue ? (100m * fraction.Value).ToString(places == 1 ? "0.0" : "0.#", Numbers) + "%" : "—";
        }

        internal static string Share(decimal tokens, decimal total)
        {
            if (total <= 0) return "—";
            decimal ratio = tokens / total;
            return ratio > 0 && ratio < .001m ? "<0.1%" : Percent(ratio, 1);
        }

        // A rounded 0% or 100% would hide a known remaining token or cache miss.
        private static string BoundedPercent(decimal? fraction, int places)
        {
            if (fraction > 0 && fraction < .001m) return "<0.1%";
            if (fraction >= .9995m && fraction < 1) return ">99.9%";
            return Percent(fraction, places);
        }

        private static string ShortNumber(decimal number)
        {
            if (number >= 10000000000000000m) return "≈" + number.ToString("0.##E+0", Numbers);
            if (number >= 1000000000000m) return "≈" + (number / 1000000000000m).ToString("0.##", Numbers) + "万亿";
            if (number >= 100000000m) return "≈" + (number / 100000000m).ToString("0.##", Numbers) + "亿";
            if (number >= 10000m) return "≈" + (number / 10000m).ToString("0.##", Numbers) + "万";
            return number.ToString("N0", Numbers);
        }

        private static string ContextNumber(long? tokens, bool estimated, bool compact)
        {
            if (!(tokens >= 0)) return "—";
            string value = compact ? ShortNumber(tokens.Value) : Count(tokens);
            return estimated && value[0] != '≈' ? "≈" + value : value;
        }

        internal static string ContextLine(IndicatorSnapshot data, bool compact)
        {
            return "已用 " + ContextNumber(data.ContextUsed, data.ContextEstimated, compact) + " / 上限 " + ContextNumber(data.ContextLimit, false, compact);
        }

        internal static string RemainingLine(IndicatorSnapshot data, bool compact)
        {
            return RemainingLine(data, compact, false);
        }

        private static string RemainingLine(IndicatorSnapshot data, bool compact, bool preserveEndpoints)
        {
            long? left = data.ContextRemaining;
            if (!left.HasValue) return "剩余 —";
            var fraction = (decimal)left.Value / data.ContextLimit.Value;
            return "剩余 " + ContextNumber(left, data.ContextEstimated, compact) + " token  ·  " + (data.ContextEstimated ? "≈" : "") +
                (preserveEndpoints ? BoundedPercent(fraction, 0) : Percent(fraction, 0));
        }

        private static float TextWidth(Graphics g, Font font, string text)
        {
            return g.MeasureString(text, font, PointF.Empty, StringFormat.GenericTypographic).Width + 2;
        }

        private static void Text(Graphics g, Font font, Color color, string value, float x, float y, float width, float height, bool right)
        {
            if (width <= 1 || string.IsNullOrEmpty(value)) return;
            using (var brush = new SolidBrush(color))
            using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                format.FormatFlags = (format.FormatFlags | StringFormatFlags.NoWrap) & ~StringFormatFlags.NoClip;
                format.Alignment = right ? StringAlignment.Far : StringAlignment.Near;
                format.LineAlignment = StringAlignment.Center;
                format.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(value, font, brush, new RectangleF(x, y, width, height), format);
            }
        }

        private static void Meter(Graphics g, IndicatorPalette c, Color ink, float x, float y, float width, decimal? fraction)
        {
            Fill(g, c.Track, x, y, width, 4, 2);
            if (fraction > 0) Fill(g, ink, x, y, width * (float)Math.Min(1m, fraction.Value), 4, 2);
        }

        private static void Note(Graphics g, Font font, Color color, string value, float x, float y, float width, int lines)
        {
            if (lines == 0) return;
            if (lines == 1) { Text(g, font, color, value, x, y, width, 16, false); return; }
            using (var brush = new SolidBrush(color))
            using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                format.FormatFlags = (format.FormatFlags | StringFormatFlags.LineLimit) & ~(StringFormatFlags.NoWrap | StringFormatFlags.NoClip);
                format.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(value, font, brush, new RectangleF(x, y + 1, width, 33), format);
            }
        }

        private static void Breakdown(Graphics g, CardPlan plan, IndicatorPalette c, float x, float y, float width)
        {
            Fill(g, c.Track, x, y, width, 5, 2.5f);
            decimal total = plan.EstimatedTotal;
            if (total <= 0) return;
            var state = g.Save();
            using (var clip = Rounded(x, y, width, 5, 2.5f)) g.SetClip(clip, CombineMode.Intersect);
            float left = x;
            decimal cumulative = 0;
            foreach (var item in plan.Entries)
            {
                cumulative += item.Tokens;
                float right = x + width * (float)(cumulative / total);
                if (right > left)
                    using (var brush = new SolidBrush(item.Color)) g.FillRectangle(brush, left, y, right - left, 5);
                left = right;
            }
            g.Restore(state);
        }

        private static void Legend(Graphics g, CardPlan plan, IndicatorPalette c, Font textFont, Font smallFont, float pad, float width)
        {
            if (plan.Entries.Length == 0)
            {
                Text(g, textFont, c.Secondary, "尚无可量化分项", pad, plan.LegendTop - 2, width, 18, false);
                return;
            }
            float columnGap = 15;
            float cell = (width - columnGap * (plan.Columns - 1)) / plan.Columns;
            float shareWidth = TextWidth(g, smallFont, "100.0%") + 2;
            bool stacked = plan.LegendRowHeight >= 30;
            for (int i = 0; i < plan.Entries.Length; i++)
            {
                var entry = plan.Entries[i];
                float x = pad + (i % plan.Columns) * (cell + columnGap);
                float y = plan.LegendTop + (i / plan.Columns) * plan.LegendRowHeight;
                string value = "≈" + entry.Tokens.ToString("N0", Numbers);
                float reserveLabel = stacked ? 0 : Math.Min(TextWidth(g, textFont, entry.Label), cell * .41f);
                float valueLimit = cell - shareWidth - reserveLabel - 20;
                if (TextWidth(g, smallFont, value) > valueLimit) value = "≈" + ShortNumber(entry.Tokens).TrimStart('≈');
                if (TextWidth(g, smallFont, value) > valueLimit) value = "≈" + entry.Tokens.ToString("0.#E+0", Numbers);
                float valueWidth = Math.Min(valueLimit, TextWidth(g, smallFont, value) + 1);
                float amountRight = x + cell - shareWidth - 5;
                float valueY = y + (stacked ? 12 : -2);
                Fill(g, entry.Color, x, y + 5, 7, 7, 2);
                Text(g, textFont, c.Foreground, entry.Label, x + 12, y - 2, stacked ? cell - 12 : amountRight - valueWidth - x - 15, 18, false);
                Text(g, smallFont, c.Secondary, value, stacked ? x + 12 : amountRight - valueWidth, valueY, stacked ? cell - shareWidth - 18 : valueWidth, 18, !stacked);
                Text(g, smallFont, c.Foreground, Share(entry.Tokens, plan.EstimatedTotal), x + cell - shareWidth, valueY, shareWidth, 18, true);
            }
        }

        private static void Metric(Graphics g, IndicatorPalette c, Font label, Font number, string name, long? tokens, float x, float y, float width)
        {
            Text(g, label, c.Secondary, name, x, y, width, 15, false);
            string s = Count(tokens);
            if (tokens >= 0 && TextWidth(g, number, s) > width) s = ShortNumber(tokens.Value);
            Text(g, number, c.Foreground, s, x, y + 16, width, 19, false);
        }

        private static void HitLine(Graphics g, IndicatorPalette c, Font font, string name, long? count, float x, float y, float width)
        {
            string text = name + "  " + Count(count);
            if (count >= 0 && TextWidth(g, font, text) > width) text = name + "  " + ShortNumber(count.Value);
            Text(g, font, c.Secondary, text, x, y, width, 16, false);
        }

        internal static string ReasonShare(long? reasoning, long? output)
        {
            return reasoning >= 0 && output > 0 && reasoning <= output ? BoundedPercent((decimal)reasoning.Value / output.Value, 1) : "—";
        }

        internal static string ReasonShare(IndicatorReasoning r)
        {
            return r.ShareUnavailable ? "—" : ReasonShare(r.Reasoning, r.Output);
        }

        internal static string FittedNumber(Graphics g, Font font, decimal? value, float width)
        {
            if (!(value >= 0)) return "—";
            decimal n = value.Value;
            if (n > 0 && n < .1m) return "<0.1";
            bool integer = decimal.Truncate(n) == n;
            string exact = n.ToString(integer ? "N0" : "N1", Numbers);
            if (!integer && decimal.Round(n, 1) != n) exact = "≈" + exact;
            if (exact.Length <= 3 || TextWidth(g, font, exact) <= width) return exact;
            string compact = ShortNumber(n);
            if (!integer && n < 10000) compact = "≈" + compact;
            if (TextWidth(g, font, compact) <= width) return compact;
            compact = "≈" + n.ToString("0.#E+0", Numbers).Replace("E+", "E");
            if (TextWidth(g, font, compact) <= width) return compact;
            return "≈" + n.ToString("0E+0", Numbers).Replace("E+", "E");
        }

        private static string Given(string value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim().Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string ScopeTitle(IndicatorReasoning r)
        {
            return string.IsNullOrWhiteSpace(r.Scope) ? "轮次推理" : Given(r.Scope, "") + "推理";
        }

        private static string ContextPercent(IndicatorSnapshot data)
        {
            return (data.ContextEstimated && data.ContextFraction.HasValue ? "≈" : "") + BoundedPercent(data.ContextFraction, 0);
        }

        private static string ContextTitle(IndicatorSnapshot data)
        {
            return !(data.ContextUsed >= 0 && data.ContextLimit > 0) && data.NativePercent >= 0 && data.NativePercent <= 100 ?
                "上下文原圆环" : "上下文占用";
        }

        private static string SessionTitle(IndicatorSnapshot data)
        {
            return string.IsNullOrWhiteSpace(data.UsageNote) || data.UsageNote.StartsWith("本对话累计", StringComparison.Ordinal) ?
                "会话累计" : "会话已观测用量";
        }

        private static void Rule(Graphics g, IndicatorPalette c, float x, float y, float width)
        {
            using (var line = new Pen(c.Track, 1)) g.DrawLine(line, x, y, x + width, y);
        }

        private static void NumberField(Graphics g, IndicatorPalette c, Font font, string name, decimal? n,
            float x, float y, float width, bool right)
        {
            float labelWidth = TextWidth(g, font, name) + 3;
            string value = FittedNumber(g, font, n, width - labelWidth);
            float offset = right ? Math.Max(0, width - labelWidth - TextWidth(g, font, value)) : 0;
            Text(g, font, c.Secondary, name, x + offset, y, labelWidth, 17, false);
            Text(g, font, c.Foreground, value, x + offset + labelWidth, y, width - offset - labelWidth, 17, false);
        }

        private static void ModelHeader(Graphics g, CardPlan p, IndicatorPalette c, IndicatorReasoning r,
            Font heading, Font body, Font small, float pad, float width)
        {
            bool large = p.Reason.View == ReasonView.Full;
            string state = Given(r.State, "待核实");
            if (!state.StartsWith("本轮", StringComparison.Ordinal) && !state.StartsWith("当前轮", StringComparison.Ordinal))
                state = "本轮 " + state;
            string model = Given(r.Model, "模型未知");
            float chip = Math.Min(TextWidth(g, small, state) + 15, width * .40f);
            if (TextWidth(g, heading, model) > width - chip - 8)
            {
                int source = model.IndexOf(" · ", StringComparison.Ordinal);
                if (source > 0) model = model.Substring(0, source);
                if (width < 238 && TextWidth(g, heading, model) > width - chip - 8 && state.StartsWith("本轮 ", StringComparison.Ordinal))
                {
                    state = state.Substring(3);
                    chip = Math.Min(TextWidth(g, small, state) + 15, width * .40f);
                }
            }
            Font modelFont = TextWidth(g, heading, model) <= width - chip - 8 ? heading : body;
            float y = large ? 11 : 7;
            Fill(g, c.Track, pad + width - chip, y + 1, chip, 20, 6);
            Text(g, small, c.Secondary, state, pad + width - chip + 7, y + 1, chip - 14, 20, false);
            Text(g, modelFont, c.Foreground, model, pad, y - 2, width - chip - 8, 25, false);
            string level = "请求等级  " + Given(r.Effort, "未知");
            string speed = "速度  " + Given(r.Speed, "未知");
            float speedWidth = Math.Min(width * .46f, TextWidth(g, body, speed) + 3);
            float propertiesY = large ? 37 : p.Reason.View == ReasonView.Minimum ? 26 : 30;
            Text(g, body, c.Secondary, level, pad, propertiesY, width - speedWidth - 6, 18, false);
            Text(g, body, c.Secondary, speed, pad + width - speedWidth, propertiesY, speedWidth, 18, true);
            Rule(g, c, pad, p.Reason.TurnTop - 6, width);
        }

        private static void TurnKpis(Graphics g, CardPlan p, IndicatorPalette c, IndicatorReasoning r, Font title,
            Font hero, Font small, float pad, float width)
        {
            var v = p.Reason;
            int y = v.TurnTop;
            bool full = v.View == ReasonView.Full;
            Text(g, title, c.Foreground, ScopeTitle(r), pad, y, width - 40, 18, false);
            Text(g, small, c.Secondary, "token", pad + width - 38, y, 38, 18, true);
            float cell = width / 3;
            float numbersY = y + (full ? 21 : 16);
            float numberHeight = full ? 30 : 24;
            float labelsY = numbersY + numberHeight;
            string share = ReasonShare(r);
            if (TextWidth(g, hero, share) > cell - 3) share = share.Replace(".0%", "%").Replace(">99.9%", ">99%");
            string[] values = { FittedNumber(g, hero, r.Reasoning, cell - 5), FittedNumber(g, hero, r.Output, cell - 5), share };
            string[] labels = { "推理", width >= 302 ? "输出（含推理）" : "总输出", "推理占输出" };
            for (int i = 0; i < 3; i++)
            {
                float x = pad + i * cell;
                Text(g, hero, i == 0 ? c.Context : c.Foreground, values[i], x, numbersY, cell - 3, numberHeight, false);
                Text(g, small, c.Secondary, labels[i], x, labelsY, cell - 2, 16, false);
            }
        }

        private static void LastRequest(Graphics g, CardPlan p, IndicatorPalette c, IndicatorReasoning r,
            Font body, Font small, float pad, float width)
        {
            bool full = p.Reason.View == ReasonView.Full;
            float y = p.Reason.TurnTop + (full ? 72 : 58);
            string latest = full ? "最近有回执请求" : "最近回执";
            float label = TextWidth(g, body, latest) + (full ? 16 : 7);
            float cell = (width - label) / 2;
            Text(g, body, c.Secondary, latest, pad, y, label, 17, false);
            NumberField(g, c, body, "推理", r.LastReasoning, pad + label, y, cell - 2, false);
            NumberField(g, c, body, "输出", r.LastOutput, pad + label + cell, y, cell, false);
            if (p.Reason.LastIdentityTop >= 0)
            {
                float levelWidth = Math.Min(width * .39f, TextWidth(g, small, "档位 " + Given(r.LastEffort, "未知")) + 3);
                Text(g, small, c.Secondary, "请求模型 " + Given(r.LastModel, "未知"), pad, p.Reason.LastIdentityTop,
                    width - levelWidth - 8, 16, false);
                Text(g, small, c.Secondary, "档位 " + Given(r.LastEffort, "未知"), pad + width - levelWidth,
                    p.Reason.LastIdentityTop, levelWidth, 16, true);
            }
            y = p.Reason.ReasonNoteTop - 19;
            cell = width / 3;
            bool narrow = width < 305;
            NumberField(g, c, small, narrow ? "有回执" : "已回报请求", r.Requests, pad, y, cell - 2, false);
            NumberField(g, c, small, full ? "每请求均值" : "均值", r.MeanReasoning, pad + cell, y, cell - 2, false);
            NumberField(g, c, small, full ? "推理峰值" : "峰值", r.PeakReasoning, pad + 2 * cell, y, cell, false);
        }

        private static void AgentRows(Graphics g, ReasonCardPlan p, IndicatorPalette c, Font title, Font body,
            Font small, float pad, float width)
        {
            if (p.AgentRows == 0) return;
            float labelWidth = width * .52f;
            float columnWidth = (width - labelWidth) / 2;
            string name = "已观测智能体" + (p.AgentRows < p.Agents.Length ? " · " + p.Agents.Length + " 组" : "");
            Text(g, title, c.Foreground, name, pad, p.AgentTop, labelWidth, 18, false);
            Text(g, small, c.Secondary, "推理", pad + labelWidth, p.AgentTop, columnWidth, 18, true);
            Text(g, small, c.Secondary, "总输出", pad + labelWidth + columnWidth, p.AgentTop, columnWidth, 18, true);
            int pitch = p.View == ReasonView.Full ? 18 : 17;
            for (int i = 0; i < p.AgentRows; i++)
            {
                float y = p.AgentTop + 19 + i * pitch;
                var a = p.Agents[i];
                Text(g, body, c.Secondary, Given(a.Label, "智能体"), pad, y, labelWidth - 8, 17, false);
                Text(g, body, c.Foreground, FittedNumber(g, body, a.Reasoning, columnWidth), pad + labelWidth, y, columnWidth, 17, true);
                Text(g, body, c.Foreground, FittedNumber(g, body, a.Output, columnWidth), pad + labelWidth + columnWidth, y, columnWidth, 17, true);
            }
        }

        private static void ContextAmounts(Graphics g, IndicatorPalette c, IndicatorSnapshot data, Font body,
            float pad, float y, float width, float remainingWidth)
        {
            string amount = ContextLine(data, false) + " token";
            if (TextWidth(g, body, amount) > width) amount = ContextLine(data, true);
            Text(g, body, c.Secondary, amount, pad, y, width, 17, false);
            string left = RemainingLine(data, false, true);
            if (TextWidth(g, body, left) > remainingWidth) left = RemainingLine(data, true, true);
            Text(g, body, c.Foreground, left, pad, y + 18, remainingWidth, 17, false);
        }

        private static string Compression(Graphics g, Font font, IndicatorReasoning r, float maxWidth)
        {
            string name = "会话压缩 ";
            string text = name + FittedNumber(g, font, r.Compressions, maxWidth - TextWidth(g, font, name + " 次")) + " 次";
            if (TextWidth(g, font, text) <= maxWidth) return text;
            return "压缩 " + FittedNumber(g, font, r.Compressions, maxWidth - TextWidth(g, font, "压缩  次")) + " 次";
        }

        private static void ContextSection(Graphics g, CardPlan p, IndicatorPalette c, IndicatorSnapshot data,
            Font title, Font body, Font small, Font number, float pad, float width)
        {
            int y = p.Reason.ContextTop;
            Rule(g, c, pad, y - 6, width);
            Text(g, title, c.Foreground, ContextTitle(data), pad, y, width * .63f, 19, false);
            Text(g, number, c.Context, ContextPercent(data), pad + width * .62f, y, width * .38f, 19, true);
            string compression = Compression(g, small, data.Reasoning, width * .41f);
            float compWidth = Math.Min(width * .41f, TextWidth(g, small, compression) + 2);
            ContextAmounts(g, c, data, body, pad, y + 21, width, width - compWidth - 7);
            Text(g, small, c.Secondary, compression, pad + width - compWidth, y + 39, compWidth, 17, true);
            Meter(g, c, c.Context, pad, y + 59, width, data.ContextFraction);
            string contextKind = data.PartsFromLastSample ? "最近采样构成估算" : "可见内容构成估算";
            if (p.Reason.View == ReasonView.Compact)
            {
                LegendEntry largest = null;
                foreach (var item in p.Entries)
                    if (largest == null || item.Tokens > largest.Tokens) largest = item;
                string name = contextKind + (largest == null ? "" : " · " + p.Entries.Length + " 项");
                string fraction = largest == null ? "暂无分项" : largest.Label + " " + Share(largest.Tokens, p.EstimatedTotal);
                float rightWidth = Math.Min(width * .48f, TextWidth(g, small, fraction) + 3);
                Text(g, small, c.Secondary, name, pad, y + 63, width - rightWidth - 5, 17, false);
                Text(g, small, c.Foreground, fraction, pad + width - rightWidth, y + 63, rightWidth, 17, true);
                return;
            }
            Text(g, body, c.Foreground, contextKind, pad, y + 73, width * .60f, 17, false);
            Text(g, small, c.Secondary, "各项占可估合计", pad + width * .60f, y + 73, width * .40f, 17, true);
            Breakdown(g, p, c, pad, y + 94, width);
            Legend(g, p, c, body, small, pad, width);
            Note(g, small, c.Secondary, p.Reason.ContextNote, pad, p.NoteTop, width, p.ContextNoteLines);
        }

        private static void SessionSection(Graphics g, CardPlan p, IndicatorPalette c, IndicatorSnapshot data,
            Font title, Font body, Font small, Font number, float pad, float width)
        {
            Rule(g, c, pad, p.UsageTop - 5, width);
            Text(g, title, c.Foreground, SessionTitle(data), pad, p.UsageTop, width * .78f, 18, false);
            Text(g, small, c.Secondary, "token", pad + width * .78f, p.UsageTop, width * .22f, 18, true);
            float third = width / 3;
            Metric(g, c, small, number, "输入", data.TotalInput, pad, p.UsageTop + 19, third - 4);
            Metric(g, c, small, number, "输出", data.TotalOutput, pad + third, p.UsageTop + 19, third - 4);
            Metric(g, c, small, number, "其中推理", data.TotalReasoning, pad + third * 2, p.UsageTop + 19, third);
            float lineHeight = p.Reason.View == ReasonView.Full ? 18 : 17;
            Text(g, body, c.Foreground, "输入缓存命中率", pad, p.CacheTop, width * .68f, lineHeight, false);
            Text(g, number, c.Cache, BoundedPercent(data.CacheFraction, 1), pad + width * .68f, p.CacheTop, width * .32f, lineHeight, true);
            if (p.Reason.View == ReasonView.Full) Meter(g, c, c.Cache, pad, p.CacheTop + 21, width, data.CacheFraction);
            NumberField(g, c, small, "命中", data.CacheHit, pad, p.HitTop, width / 2 - 3, false);
            NumberField(g, c, small, "未命中", data.CacheMiss, pad + width / 2, p.HitTop, width / 2, true);
            if (p.Reason.View == ReasonView.Full) Note(g, small, c.Secondary, data.UsageNote, pad, p.FooterTop, width, p.UsageNoteLines);
        }

        private static void SmallFooter(Graphics g, CardPlan p, IndicatorPalette c, IndicatorSnapshot data,
            Font body, Font small, float pad, float width)
        {
            Rule(g, c, pad, p.Reason.ContextTop - 3, width);
            string context = ContextTitle(data) + " " + ContextPercent(data);
            string compression = Compression(g, small, data.Reasoning, width * .45f);
            float rightWidth = Math.Min(width * .45f, TextWidth(g, small, compression) + 2);
            Text(g, body, c.Foreground, context, pad, p.Reason.ContextTop, width - rightWidth - 4, 18, false);
            Text(g, small, c.Secondary, compression, pad + width - rightWidth, p.Reason.ContextTop, rightWidth, 18, true);
            const string details = "明细见托盘";
            rightWidth = TextWidth(g, small, details) + 1;
            Text(g, body, c.Foreground, "缓存命中率 " + BoundedPercent(data.CacheFraction, 1), pad, p.CacheTop, width - rightWidth - 4, 18, false);
            Text(g, small, c.Secondary, details, pad + width - rightWidth, p.CacheTop, rightWidth, 18, true);
        }

        private static void ReasonCard(Graphics g, CardPlan p, IndicatorPalette c, IndicatorSnapshot data)
        {
            const string family = "Microsoft YaHei UI";
            var layout = p.Reason;
            var r = data.Reasoning;
            bool full = layout.View == ReasonView.Full;
            bool minimum = layout.View == ReasonView.Minimum;
            float pad = full ? 16 : 12;
            float width = p.Width - 2 * pad;
            using (var heading = new Font(family, full ? 17 : minimum ? 14 : 15, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var title = new Font(family, full ? 13.5f : 12, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var hero = new Font(family, full ? 23 : minimum ? 16 : 18, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var body = new Font(family, full ? 12 : 11.5f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var small = new Font(family, full ? 11.5f : 10.75f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var number = new Font(family, full ? 14 : 12.5f, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                ModelHeader(g, p, c, r, heading, body, small, pad, width);
                if (layout.View == ReasonView.Pending)
                {
                    Text(g, title, c.Foreground, ScopeTitle(r), pad, layout.TurnTop, width, 19, false);
                    Text(g, body, c.Secondary, "尚无可核实的推理用量", pad, layout.TurnTop + 22, width, 18, false);
                    Note(g, small, c.Secondary, string.IsNullOrWhiteSpace(r.Note) ? data.ContextNote : r.Note,
                        pad, layout.ReasonNoteTop, width, layout.ReasonNoteLines);
                    return;
                }
                TurnKpis(g, p, c, r, title, hero, small, pad, width);
                if (!minimum) LastRequest(g, p, c, r, body, small, pad, width);
                Note(g, small, c.Secondary, r.Note, pad, layout.ReasonNoteTop, width, layout.ReasonNoteLines);
                if (minimum || layout.View == ReasonView.Brief)
                {
                    SmallFooter(g, p, c, data, body, small, pad, width);
                    return;
                }
                AgentRows(g, layout, c, title, body, small, pad, width);
                ContextSection(g, p, c, data, title, body, small, number, pad, width);
                SessionSection(g, p, c, data, title, body, small, number, pad, width);
            }
        }

        internal static void DrawCard(Graphics g, CardPlan p, IndicatorSnapshot data, bool dark)
        {
            Configure(g, p.Scale);
            var c = IndicatorPalette.Create(dark);
            using (var back = new SolidBrush(c.Background))
            using (var border = new Pen(c.Border, 1f))
            using (var shape = Rounded(.65f, .65f, p.Width - 1.3f, p.Height - 1.3f, 10))
            {
                g.FillPath(back, shape);
                g.DrawPath(border, shape);
            }
            if (p.Reason != null) { ReasonCard(g, p, c, data); return; }
            const string family = "Microsoft YaHei UI";
            const float pad = 14;
            float width = p.Width - 2 * pad;
            using (var title = new Font(family, 13f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var body = new Font(family, 11.5f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var small = new Font(family, 10.75f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var number = new Font(family, 13f, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                Text(g, title, c.Foreground, "上下文占用", pad, 9, width * .57f, 20, false);
                string pct = Percent(data.ContextFraction, 0);
                if (data.ContextEstimated && data.ContextFraction.HasValue) pct = "≈" + pct;
                Text(g, number, c.Context, pct, pad + width * .56f, 9, width * .44f, 20, true);
                string amount = ContextLine(data, false) + " token";
                if (TextWidth(g, body, amount) > width) amount = ContextLine(data, true);
                Text(g, body, c.Secondary, amount, pad, 31, width, 18, false);
                string remaining = RemainingLine(data, false);
                if (TextWidth(g, body, remaining) > width) remaining = RemainingLine(data, true);
                Text(g, body, c.Foreground, remaining, pad, 49, width, 18, false);
                Meter(g, c, c.Context, pad, 72, width, data.ContextFraction);
                Text(g, body, c.Foreground, data.PartsFromLastSample?"最近本地采样构成（估算）":"可见内容构成估算", pad, 83, width * .56f, 17, false);
                Text(g, small, c.Secondary, "各项占可估合计", pad + width * .56f, 83, width * .44f, 17, true);
                Breakdown(g, p, c, pad, 105, width);
                Legend(g, p, c, body, small, pad, width);
                Note(g, small, c.Secondary, data.ContextNote, pad, p.NoteTop - 1, width, p.ContextNoteLines);
                using (var line = new Pen(c.Track, 1)) g.DrawLine(line, pad, p.Divider, p.Width - pad, p.Divider);
                Text(g, title, c.Foreground, "本会话累计", pad, p.UsageTop - 2, width * .7f, 18, false);
                Text(g, small, c.Secondary, "token", pad + width * .7f, p.UsageTop - 2, width * .3f, 18, true);
                float third = width / 3;
                Metric(g, c, small, number, "输入", data.TotalInput, pad, p.UsageTop + 18, third - 4);
                Metric(g, c, small, number, "输出", data.TotalOutput, pad + third, p.UsageTop + 18, third - 4);
                Metric(g, c, small, number, "其中推理", data.TotalReasoning, pad + third * 2, p.UsageTop + 18, third);
                Text(g, body, c.Foreground, "输入缓存命中率", pad, p.CacheTop, width * .72f, 16, false);
                Text(g, number, c.Cache, Percent(data.CacheFraction, 1), pad + width * .68f, p.CacheTop, width * .32f, 16, true);
                Meter(g, c, c.Cache, pad, p.CacheTop + 20, width, data.CacheFraction);
                HitLine(g, c, small, "命中", data.CacheHit, pad, p.HitTop, width / 2 - 5);
                HitLine(g, c, small, "未命中", data.CacheMiss, pad + width / 2 + 3, p.HitTop, width / 2 - 3);
                Note(g, small, c.Secondary, data.UsageNote, pad, p.FooterTop + 2, width, p.UsageNoteLines);
            }
        }
    }
}
