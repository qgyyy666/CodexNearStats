using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using WinUia;

namespace DesktopMonitor.Nearby
{
    public enum SurfaceStatus
    {
        Available, NoForegroundHost, MultipleHostWindows, InactiveWindow, NoComposer, NoContextRing,
        NoCurrentRow, Ambiguous, Modal, SourceChanged, TimedOut, ProviderUnavailable,
        AmbiguousComposer, AmbiguousContextRing, AmbiguousCurrentTitle, ConflictingGeometry, NoSafePlacement
    }

    public sealed class SurfaceObservation
    {
        private readonly string title;
        public SurfaceStatus Status { get; private set; }
        public IntPtr WindowHandle { get; private set; }
        public uint ProcessId { get; private set; }
        public Rectangle ComposerBounds { get; private set; }
        public Rectangle RingBounds { get; private set; }
        public int? RingPercent { get; private set; }
        public string CurrentRowStamp { get; private set; }
        public bool UsedHeaderWithoutRow { get; internal set; }
        public bool HasTitle { get { return !String.IsNullOrEmpty(title); } }
        public Rectangle[] ProtectedBounds { get; internal set; }
        public Rectangle[] VerifiedSideBounds { get; internal set; }
        public int AllowedSides { get; internal set; }

        internal SurfaceObservation(SurfaceStatus status, IntPtr hwnd, uint pid, Rectangle editor,
            Rectangle ring, int? percent, string rowStamp, string exactTitle)
        {
            Status = status; WindowHandle = hwnd; ProcessId = pid; ComposerBounds = editor; RingBounds = ring;
            RingPercent = percent; CurrentRowStamp = rowStamp; title = exactTitle;
            ProtectedBounds = new Rectangle[0]; VerifiedSideBounds = new Rectangle[4];
        }

        public bool TitleMatches(string candidate)
        {
            return HasTitle && String.Equals(title, candidate, StringComparison.Ordinal);
        }

        internal static SurfaceObservation Missing(SurfaceStatus status)
        {
            return new SurfaceObservation(status, IntPtr.Zero, 0, Rectangle.Empty, Rectangle.Empty, null, null, null);
        }
    }

    internal sealed class SurfaceNode
    {
        internal IUIAutomationElement Native;
        internal int Type;
        internal string Role, Css, Aria, Id;
        internal bool Offscreen, Focusable, Password, Dialog, Actionable;
        internal Rectangle Bounds;
    }

    internal enum SurfaceQuery { MainControls, RowMarkers, HeaderMarkers, TitleContents, FooterGeometry }

    // The provider prefilters candidates. All ownership, uniqueness, title and placement decisions
    // are made below, identically for the real accessibility provider and the synthetic tree tests.
    internal abstract class SurfaceTree
    {
        internal abstract SurfaceNode Root { get; }
        internal abstract IList<SurfaceNode> Find(SurfaceNode scope, SurfaceQuery query, int maximum);
        internal abstract SurfaceNode Parent(SurfaceNode node);
        internal abstract bool Same(SurfaceNode first, SurfaceNode second);
        internal abstract SurfaceNode Refresh(SurfaceNode node);
        internal abstract SurfaceNode LabeledBy(SurfaceNode node);
        internal abstract bool ChatToolbar(SurfaceNode node);
        internal abstract bool ChatList(SurfaceNode node);
        internal abstract int? RingPercent(SurfaceNode node);
        internal abstract string TitleText(SurfaceNode provenLeaf);
        internal abstract string Stamp(SurfaceNode node);
        internal abstract bool DisplaySpace(Rectangle ring, out Rectangle area, out float scale);
        internal abstract bool BlankAt(Rectangle candidate, SurfaceNode footer);

        protected virtual SurfaceNode HitParent(SurfaceNode node) { return Parent(node); }

        internal bool PlainHitInside(SurfaceNode hit, SurfaceNode scope)
        {
            for (int depth = 0; depth < 24 && hit != null && SurfaceProbe.Plain(hit); depth++)
            {
                if (Same(hit, scope)) return true;
                hit = HitParent(hit);
            }
            return false;
        }
    }

    internal sealed class SurfaceFailure : Exception
    {
        internal readonly SurfaceStatus Status;
        internal SurfaceFailure(SurfaceStatus status) { Status = status; }
    }

    internal sealed class SurfaceWitness
    {
        private IntPtr window;
        private string header, title, row, stamp;

        internal void Clear() { window = IntPtr.Zero; header = title = row = stamp = null; }

        internal string Link(IntPtr hwnd, string rowStamp, string headerStamp, string headerTitle)
        {
            if (headerStamp == null || headerTitle == null)
            {
                if (window == hwnd && rowStamp != null && row == rowStamp) return stamp;
                Clear();
                return rowStamp;
            }
            if (window != hwnd || header != headerStamp || title != headerTitle || rowStamp != null && row != null && row != rowStamp)
            {
                window = hwnd; header = headerStamp; title = headerTitle; row = rowStamp;
                stamp = rowStamp ?? ("header-" + Guid.NewGuid().ToString("N"));
            }
            else if (rowStamp != null) row = rowStamp;
            return stamp;
        }
    }

    internal static class SurfaceProbe
    {
        internal static bool GeometryOnly(bool foregroundOnly, IntPtr host, IntPtr foreground)
        {
            if(host==foreground)return false;
            if(foregroundOnly)throw new SurfaceFailure(SurfaceStatus.InactiveWindow);
            return true;
        }
        internal const int Button = 50000, Edit = 50004, Link = 50005, Image = 50006, ListItem = 50007,
            Progress = 50012, Tab = 50019, Text = 50020, TreeItem = 50024, Custom = 50025, Group = 50026,
            DataItem = 50029, Document = 50030, Pane = 50033, Window = 50032;
        internal const string OldRow = "row-jglhIe", OldLabel = "viewport-CyJYLD", OldLayout = "group/thread-scroll-layout";
        internal static readonly string[] HeaderIds = { "conversation-title", "chat-title", "thread-title" };
        internal static readonly string[] RowIds = { "conversation-row-title", "chat-row-title", "thread-row-title" };
        internal static readonly string[] ListIds = { "conversation-list", "thread-list", "chat-list" };
        internal static readonly string[] ToolbarIds = { "conversation-toolbar", "chat-toolbar", "thread-toolbar" };
        internal static readonly string[] MeterNames = { "Context usage", "Context window usage", "上下文用量", "上下文使用量" };
        private static readonly string[] ComposerIds = { "composer", "chat-composer", "thread-composer", "conversation-composer", "composer-form" };
        private static readonly string[] LayoutIds = { "chat-layout", "conversation-layout", "thread-layout" };
        internal const string English = "Context usage: ", Chinese = "上下文用量：";

        internal static bool Token(string value, string token)
        {
            if (String.IsNullOrEmpty(value)) return false;
            return Array.IndexOf(value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries), token) >= 0;
        }

        internal static bool Flag(string aria, string flag)
        {
            if (String.IsNullOrEmpty(aria)) return false;
            foreach (string part in aria.Split(';')) if (String.Equals(part.Trim(), flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static bool Known(string value, params string[] choices) { return Array.IndexOf(choices, value) >= 0; }

        internal static int? Percentage(string value)
        {
            if (String.IsNullOrEmpty(value) || !value.EndsWith("%", StringComparison.Ordinal)) return null;
            int prefix = value.StartsWith(Chinese, StringComparison.Ordinal) ? Chinese.Length :
                value.StartsWith(English, StringComparison.Ordinal) ? English.Length : 0;
            if (prefix == 0 || value.Length <= prefix + 1) return null;
            string digits = value.Substring(prefix, value.Length - prefix - 1);
            int p;
            return Int32.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out p) &&
                p <= 100 && digits == p.ToString(CultureInfo.InvariantCulture) ? (int?)p : null;
        }

        internal static int? RangePercentage(object available, object minimum, object maximum, object current)
        {
            if (!(available is bool) || !(bool)available || !(minimum is double) || !(maximum is double) ||
                !(current is double) || (double)minimum != 0 || (double)maximum != 100) return null;
            double value = (double)current;
            return value >= 0 && value <= 100 && Math.Truncate(value) == value ? (int?)value : null;
        }

        internal static bool RowControl(SurfaceNode n)
        {
            return n.Type == Button || n.Type == Link || n.Type == ListItem || n.Type == TreeItem ||
                n.Type == DataItem || n.Type == Tab || Token(n.Css, OldRow);
        }

        internal static bool RingControl(SurfaceNode n)
        {
            return n.Type == Image && Known(n.Role, "img", "image", "", null) ||
                n.Type == Progress && Known(n.Role, "progressbar", "", null) || n.Type == Button && Known(n.Role, "button", "", null);
        }

        private static bool Editor(SurfaceNode n)
        {
            return (n.Type == Edit || n.Type == Document || n.Type == Custom) && n.Role == "textbox" && n.Focusable && !n.Password &&
                Flag(n.Aria, "multiline=true") && !Flag(n.Aria, "readonly=true") && !Flag(n.Aria, "disabled=true");
        }

        private static bool Visible(SurfaceNode n, Rectangle frame)
        {
            return n != null && !n.Offscreen && n.Bounds.Width > 0 && n.Bounds.Height > 0 && n.Bounds.IntersectsWith(frame);
        }

        internal static bool Plain(SurfaceNode n)
        {
            return !n.Focusable && !n.Actionable && (n.Type == Group || n.Type == Pane || n.Type == Custom || n.Type == 50021) &&
                Known(n.Role, null, "", "generic", "presentation", "none", "group", "toolbar", "form");
        }

        private static bool Transcript(SurfaceNode n)
        {
            return Known(n.Role, "article", "log", "feed", "blockquote", "code") ||
                Known(n.Id, "transcript", "chat-messages", "conversation-messages", "message-list");
        }

        private static List<SurfaceNode> Parents(SurfaceTree tree, SurfaceNode node)
        {
            var result = new List<SurfaceNode>();
            for (int i = 0; i < 28; i++)
            {
                node = tree.Parent(node);
                if (node == null || node.Type == Document || node.Type == Window) break;
                result.Add(node);
            }
            return result;
        }

        private static bool HasAncestor(SurfaceTree tree, SurfaceNode node, Func<SurfaceNode, bool> match)
        {
            for (int i = 0; i < 28; i++)
            {
                node = tree.Parent(node);
                if (node == null || node.Type == Document || node.Type == Window) break;
                if (match(node)) return true;
            }
            return false;
        }

        private static bool AppearsWithin(SurfaceTree tree, SurfaceNode child, SurfaceNode scope)
        {
            return tree.Same(child, scope) || HasAncestor(tree, child, n => tree.Same(n, scope));
        }

        private static SurfaceNode Single(SurfaceNode previous, SurfaceNode next, SurfaceStatus ambiguous)
        {
            if (previous != null) throw new SurfaceFailure(ambiguous);
            return next;
        }

        private static bool RowSource(SurfaceTree tree, SurfaceNode n)
        {
            if (!RowControl(n) || !Flag(n.Aria, "current=page")) return false;
            // A navigation switch for the app can also have current=page. It is not a chat row.
            bool marked = Token(n.Css, OldRow);
            foreach (var ancestor in Parents(tree, n))
            {
                if (Transcript(ancestor)) return false;
                if (!marked && tree.ChatList(ancestor)) marked = true;
            }
            return marked;
        }

        private static bool OwnLayout(SurfaceNode n)
        {
            return Known(n.Id, ComposerIds) || Known(n.Id, LayoutIds) || Token(n.Css, OldLayout);
        }

        private static SurfaceNode CommonLayout(SurfaceTree tree, SurfaceNode editor, SurfaceNode ring,
            List<SurfaceNode> ringPath, float scale)
        {
            var editorPath = Parents(tree, editor);
            if (editorPath.Exists(Transcript) || ringPath.Exists(Transcript)) return null;
            foreach (var ep in editorPath)
            {
                if (!ep.Bounds.Contains(editor.Bounds) || !ep.Bounds.Contains(ring.Bounds)) continue;
                if (ep.Type != Group && ep.Type != Pane && ep.Type != Custom) continue;
                bool boundedForm = ep.Role == "form" && ep.Bounds.Height <= editor.Bounds.Height + 150 * scale;
                if (!OwnLayout(ep) && !boundedForm) continue;
                foreach (var rp in ringPath) if (tree.Same(ep, rp)) return ep;
            }
            return null;
        }

        private static bool NearEditor(Rectangle editor, Rectangle ring, float scale)
        {
            if (editor.IntersectsWith(ring) || editor.Width < 40 * scale || ring.Width < 4 * scale ||
                ring.Height < 4 * scale || ring.Width > 48 * scale || ring.Height > 48 * scale ||
                ring.Width > 2.2 * ring.Height || ring.Height > 2.2 * ring.Width) return false;
            int horizontal = Math.Max(editor.Left - ring.Right, ring.Left - editor.Right);
            int vertical = Math.Max(editor.Top - ring.Bottom, ring.Top - editor.Bottom);
            return horizontal <= 100 * scale && vertical <= 100 * scale;
        }

        private static SurfaceNode RowMarker(SurfaceTree tree, SurfaceNode row, Rectangle frame)
        {
            if (row == null) return null;
            var linked = tree.LabeledBy(row);
            if (linked != null && (!Visible(linked, frame) || tree.Same(linked, row) || !AppearsWithin(tree, linked, row)))
                throw new SurfaceFailure(SurfaceStatus.AmbiguousCurrentTitle);
            SurfaceNode marked = null;
            foreach (var n in tree.Find(row, SurfaceQuery.RowMarkers, 16))
            {
                if (!Visible(n, frame)) continue;
                if (!(Token(n.Css, OldLabel) && !String.IsNullOrEmpty(n.Id)) && !Known(n.Id, RowIds)) continue;
                marked = Single(marked, n, SurfaceStatus.AmbiguousCurrentTitle);
            }
            if (marked != null && linked != null && !AppearsWithin(tree, linked, marked) && !AppearsWithin(tree, marked, linked))
                throw new SurfaceFailure(SurfaceStatus.AmbiguousCurrentTitle);
            return marked ?? linked;
        }

        private static SurfaceNode HeaderMarker(SurfaceTree tree, SurfaceNode toolbar, Rectangle frame)
        {
            if (toolbar == null) return null;
            SurfaceNode marked = null;
            foreach (var n in tree.Find(toolbar, SurfaceQuery.HeaderMarkers, 16))
            {
                if (!Visible(n, frame) || !(Token(n.Css, "text-conversation-title") || Known(n.Id, HeaderIds))) continue;
                // On some layouts a button is a separate action with additional content. A label must have its own marked subtree.
                if (n.Type != Group && n.Type != Text && n.Type != Custom && n.Role != "heading") continue;
                marked = Single(marked, n, SurfaceStatus.AmbiguousCurrentTitle);
            }
            return marked;
        }

        private static SurfaceNode TitleLeaf(SurfaceTree tree, SurfaceNode marker, Rectangle frame)
        {
            if (marker == null) return null;
            bool markedText = marker.Type == Text && !marker.Focusable && !marker.Actionable;
            if (!markedText && !Plain(marker) && marker.Role != "heading") return null;
            SurfaceNode leaf = null;
            var contents = tree.Find(marker, SurfaceQuery.TitleContents, 32);
            if (markedText && contents.Count == 0) return marker;
            foreach (var n in contents)
            {
                if (!Visible(n, frame)) continue;
                if (n.Type == Text && !n.Focusable)
                {
                    // Decorative images can expose their own text descendants. They cannot name a thread.
                    bool proven = false;
                    var ancestor = n;
                    for (int i = 0; i < 12; i++)
                    {
                        ancestor = tree.Parent(ancestor);
                        if (ancestor == null) break;
                        if (tree.Same(ancestor, marker)) { proven = true; break; }
                        if (!Plain(ancestor)) break;
                    }
                    if (proven) leaf = Single(leaf, n, SurfaceStatus.AmbiguousCurrentTitle);
                }
                else if (!Plain(n) && !(n.Type == Image && !n.Focusable)) throw new SurfaceFailure(SurfaceStatus.AmbiguousCurrentTitle);
            }
            return leaf;
        }

        private static string ReadTitle(SurfaceTree tree, SurfaceNode leaf)
        {
            if (leaf == null) return null;
            string title = tree.TitleText(leaf);
            return String.IsNullOrWhiteSpace(title) || title.Length > 1024 ? null : title;
        }

        private sealed class Placement
        {
            internal readonly List<Rectangle> Protected = new List<Rectangle>();
            internal readonly Rectangle[] Verified = new Rectangle[4];
            internal int Sides;
        }

        private static Placement Place(SurfaceTree tree, Rectangle frame, Rectangle area, float scale, SurfaceNode layout,
            List<SurfaceNode> ringPath, SurfaceNode editor, SurfaceNode ring)
        {
            // Use a local footer/composer subtree whose complete bounded geometry can be fetched without names.
            // The active thread's scrolling transcript is never enumerated for geometry.
            SurfaceNode footer = null;
            foreach (var n in ringPath)
            {
                // The same editor and ring can be wrapped by the thread's drop/scroll surface.
                // Its bounds describe the entire composer, not an individual control within the footer.
                if (footer != null && !Plain(n) && footer.Bounds.Contains(editor.Bounds) &&
                    AppearsWithin(tree, editor, footer)) break;
                if (Plain(n) && Visible(n, frame) && n.Bounds.Contains(ring.Bounds) && n.Bounds.Height <= 128 * scale &&
                    (footer == null || n.Bounds.Contains(footer.Bounds))) footer = n;
                if (tree.Same(n, layout)) break;
            }
            if (footer == null) throw new SurfaceFailure(SurfaceStatus.NoSafePlacement);
            // An explicit, bounded composer/form may contain controls in rows above the footer.
            // Include those in the protection passed to the detail card as well as the badge.
            bool localForm = layout.Role == "form" || Known(layout.Id, ComposerIds);
            var protectedScope = localForm && layout.Bounds.Height <= editor.Bounds.Height + 160 * scale ? layout : footer;
            var placement = new Placement();
            placement.Protected.Add(editor.Bounds); placement.Protected.Add(ring.Bounds);
            foreach (var n in tree.Find(protectedScope, SurfaceQuery.FooterGeometry, 192))
            {
                if (Visible(n, frame) && !Plain(n) && !placement.Protected.Contains(n.Bounds))
                {
                    if (placement.Protected.Count >= 128) throw new SurfaceFailure(SurfaceStatus.NoSafePlacement);
                    placement.Protected.Add(n.Bounds);
                }
            }
            var protectedBounds = placement.Protected.ToArray();
            for (int i = 0; i < 4; i++)
            {
                var bounds = IndicatorGeometry.SideIcon(ring.Bounds, area, scale, (IndicatorSide)i);
                if (!footer.Bounds.Contains(bounds) || !IndicatorGeometry.Clear(bounds, protectedBounds) ||
                    !tree.BlankAt(bounds, footer)) continue;
                placement.Verified[i] = bounds; placement.Sides |= 1 << i;
            }
            if (placement.Sides == 0) throw new SurfaceFailure(SurfaceStatus.NoSafePlacement);
            var latestFooter = tree.Refresh(footer);
            if (!Visible(latestFooter, frame) || !Plain(latestFooter) || latestFooter.Bounds != footer.Bounds)
                throw new SurfaceFailure(SurfaceStatus.SourceChanged);
            return placement;
        }

        internal static SurfaceObservation Read(SurfaceTree tree, IntPtr hwnd, uint pid, SurfaceWitness witness)
        {
            try { return ReadComplete(tree, hwnd, pid, witness); }
            catch (SurfaceFailure ex) { witness.Clear(); return SurfaceObservation.Missing(ex.Status); }
        }

        private static SurfaceObservation ReadComplete(SurfaceTree tree, IntPtr hwnd, uint pid, SurfaceWitness witness)
        {
            SurfaceNode root = tree.Root, editor = null, ring = null, row = null, toolbar = null;
            Rectangle frame = root.Bounds;
            int? percent = null;
            var candidates = tree.Find(root, SurfaceQuery.MainControls, 64);
            foreach (var n in candidates)
                if (!n.Offscreen && (n.Bounds.IsEmpty || n.Bounds.IntersectsWith(frame)) &&
                    (n.Dialog || Known(n.Role, "dialog", "alertdialog") || Flag(n.Aria, "modal=true")))
                    throw new SurfaceFailure(SurfaceStatus.Modal);
            foreach (var n in candidates)
            {
                if (!Visible(n, frame)) continue;
                if (Editor(n)) editor = Single(editor, n, SurfaceStatus.AmbiguousComposer);
                if (RowSource(tree, n)) row = Single(row, n, SurfaceStatus.AmbiguousCurrentTitle);
                if (n.Role == "toolbar" && tree.ChatToolbar(n) && HasAncestor(tree, n, a => a.Role == "banner") &&
                    !HasAncestor(tree, n, Transcript))
                    toolbar = Single(toolbar, n, SurfaceStatus.AmbiguousCurrentTitle);
                if (!RingControl(n)) continue;
                int? value = tree.RingPercent(n);
                if (!value.HasValue) continue;
                ring = Single(ring, n, SurfaceStatus.AmbiguousContextRing); percent = value;
            }
            if (editor == null) throw new SurfaceFailure(SurfaceStatus.NoComposer);
            if (ring == null) throw new SurfaceFailure(SurfaceStatus.NoContextRing);
            Rectangle area; float scale;
            if (!tree.DisplaySpace(ring.Bounds, out area, out scale) || scale <= 0 || !frame.Contains(editor.Bounds) ||
                !frame.Contains(ring.Bounds) || !NearEditor(editor.Bounds, ring.Bounds, scale))
                throw new SurfaceFailure(SurfaceStatus.ConflictingGeometry);
            var ringPath = Parents(tree, ring);
            var layout = CommonLayout(tree, editor, ring, ringPath, scale);
            if (layout == null) throw new SurfaceFailure(SurfaceStatus.ConflictingGeometry);
            var rowLeaf = TitleLeaf(tree, RowMarker(tree, row, frame), frame);
            var headerMarker = HeaderMarker(tree, toolbar, frame);
            var headerLeaf = TitleLeaf(tree, headerMarker, frame);
            string rowTitle = ReadTitle(tree, rowLeaf), headerTitle = ReadTitle(tree, headerLeaf);
            if (headerTitle == "Chat" || headerTitle == "聊天") headerTitle = null;
            if (rowTitle != null && headerTitle != null && rowTitle != headerTitle) throw new SurfaceFailure(SurfaceStatus.SourceChanged);
            string rowStamp = rowTitle == null ? null : tree.Stamp(row);
            string headerStamp = headerTitle == null ? null : tree.Stamp(headerMarker);
            if (rowTitle != null && rowStamp == null || headerTitle != null && headerStamp == null)
                throw new SurfaceFailure(SurfaceStatus.SourceChanged);
            var placement = Place(tree, frame, area, scale, layout, ringPath, editor, ring);

            var latestEditor = tree.Refresh(editor); var latestRing = tree.Refresh(ring);
            var latestRow = rowTitle == null ? null : tree.Refresh(row);
            if (!Editor(latestEditor) || !Visible(latestEditor, frame) || latestEditor.Bounds != editor.Bounds ||
                !Visible(latestRing, frame) || latestRing.Bounds != ring.Bounds || tree.RingPercent(latestRing) != percent ||
                rowTitle != null && (!Visible(latestRow, frame) || !RowSource(tree, latestRow) || !Visible(tree.Refresh(rowLeaf), frame) ||
                    tree.TitleText(rowLeaf) != rowTitle) ||
                headerTitle != null && (!Visible(tree.Refresh(headerLeaf), frame) || tree.TitleText(headerLeaf) != headerTitle))
                throw new SurfaceFailure(SurfaceStatus.SourceChanged);
            bool hasTitle = rowTitle != null || headerTitle != null;
            string stamp = null;
            if (hasTitle) stamp = witness.Link(hwnd, rowStamp, headerStamp, headerTitle);
            else witness.Clear();
            // A fully proven empty slot can carry a waiting glyph while the independently verified
            // thread title is missing. No thread or percentage accompanies that partial observation.
            return new SurfaceObservation(hasTitle ? SurfaceStatus.Available : SurfaceStatus.NoCurrentRow, hwnd, pid,
                editor.Bounds, ring.Bounds, hasTitle ? percent : null, stamp, rowTitle ?? headerTitle)
            {
                UsedHeaderWithoutRow = rowTitle == null && headerTitle != null, AllowedSides = placement.Sides,
                ProtectedBounds = placement.Protected.ToArray(), VerifiedSideBounds = placement.Verified
            };
        }
    }

    public sealed class SurfaceReader : IDisposable
    {
        private const int TypeProperty = 30003, NameProperty = 30005, FocusProperty = 30009,
            IdProperty = 30011, ClassProperty = 30012, RoleProperty = 30101, AriaProperty = 30102, DialogProperty = 30174;
        private static readonly int[] ActionPatterns = { 30028, 30031, 30033, 30036, 30041, 30043 };
        private const TreeScope Descendants = TreeScope.TreeScope_Descendants, Element = TreeScope.TreeScope_Element;
        private readonly int ownerThread;
        private readonly References lifetime = new References();
        private readonly SurfaceWitness witness = new SurfaceWitness();
        private readonly IUIAutomation automation;
        private readonly IUIAutomationTreeWalker walker;
        private readonly IUIAutomationCacheRequest full, geometry, ringName, range;
        private readonly IUIAutomationCondition kinds, all, ringNames, meterNames, rowMarkers, headerMarkers, toolbars, lists;
        private bool disposed;

        public SurfaceReader()
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
                throw new InvalidOperationException("Use a background MTA thread for accessibility sampling.");
            ownerThread = Thread.CurrentThread.ManagedThreadId;
            try
            {
                Type coclass = Type.GetTypeFromCLSID(new Guid("e22ad333-b25f-460c-83d0-0581107395c9"), true);
                automation = lifetime.Keep((IUIAutomation)Activator.CreateInstance(coclass));
                var timed = (IUIAutomation2)automation;
                timed.ConnectionTimeout = 650; timed.TransactionTimeout = 750;
                walker = lifetime.Keep(automation.RawViewWalker);
                var raw = lifetime.Keep(automation.RawViewCondition);
                geometry = Cache(raw, 30001, TypeProperty, FocusProperty, 30022, RoleProperty);
                full = Cache(raw, 30001, TypeProperty, FocusProperty, IdProperty, ClassProperty, 30019, 30022,
                    RoleProperty, AriaProperty, DialogProperty);
                foreach (int pattern in ActionPatterns) { geometry.AddProperty(pattern); full.AddProperty(pattern); }
                ringName = Cache(raw, NameProperty);
                range = Cache(raw, 30033, 30047, 30049, 30050);
                all = lifetime.Keep(automation.CreateTrueCondition());
                using (var local = new References())
                {
                    var editors = Or(local, Equal(local, TypeProperty, SurfaceProbe.Edit), Equal(local, TypeProperty, SurfaceProbe.Document),
                        Equal(local, TypeProperty, SurfaceProbe.Custom));
                    var editor = And(local, editors, Equal(local, RoleProperty, "textbox"),
                        Contains(local, AriaProperty, "multiline=true"));
                    var ringType = Or(local, Equal(local, TypeProperty, SurfaceProbe.Image), Equal(local, TypeProperty, SurfaceProbe.Progress),
                        Equal(local, TypeProperty, SurfaceProbe.Button));
                    meterNames = lifetime.Keep(automation.CreateOrConditionFromArray(Array.ConvertAll(SurfaceProbe.MeterNames,
                        s => Equal(local, NameProperty, s))));
                    var ring = And(local, ringType, Or(local, Contains(local, NameProperty, SurfaceProbe.Chinese),
                        Contains(local, NameProperty, SurfaceProbe.English), And(local, Equal(local, TypeProperty, SurfaceProbe.Progress), meterNames)));
                    rowMarkers = lifetime.Keep(automation.CreateOrCondition(Contains(local, ClassProperty, SurfaceProbe.OldLabel),
                        Any(local, IdProperty, SurfaceProbe.RowIds)));
                    headerMarkers = lifetime.Keep(automation.CreateOrCondition(Contains(local, ClassProperty, "text-conversation-title"),
                        Any(local, IdProperty, SurfaceProbe.HeaderIds)));
                    toolbars = lifetime.Keep(automation.CreateOrCondition(Any(local, IdProperty, SurfaceProbe.ToolbarIds),
                        Any(local, NameProperty, "Chat toolbar", "聊天工具栏", "Conversation toolbar", "对话工具栏")));
                    lists = lifetime.Keep(automation.CreateOrCondition(Any(local, IdProperty, SurfaceProbe.ListIds),
                        Any(local, NameProperty, "Chat list", "Chats", "Conversations", "聊天", "聊天列表", "对话列表", "会话列表")));
                    kinds = lifetime.Keep(automation.CreateOrConditionFromArray(new[] {
                        editor, ring, Contains(local, AriaProperty, "current=page"), And(local, Equal(local, RoleProperty, "toolbar"), toolbars),
                        Equal(local, RoleProperty, "dialog"), Equal(local, RoleProperty, "alertdialog"),
                        Contains(local, AriaProperty, "modal=true"), Equal(local, DialogProperty, true) }));
                    var labels = new List<IUIAutomationCondition>();
                    for (int i = 0; i <= 100; i++)
                    {
                        string number = i.ToString(CultureInfo.InvariantCulture) + "%";
                        labels.Add(Equal(local, NameProperty, SurfaceProbe.English + number));
                        labels.Add(Equal(local, NameProperty, SurfaceProbe.Chinese + number));
                    }
                    ringNames = lifetime.Keep(automation.CreateOrConditionFromArray(labels.ToArray()));
                }
            }
            catch { lifetime.Dispose(); throw; }
        }

        private IUIAutomationCacheRequest Cache(IUIAutomationCondition raw, params int[] properties)
        {
            var cache = lifetime.Keep(automation.CreateCacheRequest()); cache.TreeFilter = raw;
            foreach (int property in properties) cache.AddProperty(property);
            return cache;
        }

        private IUIAutomationCondition Equal(References refs, int id, object value)
        {
            return refs.Keep(automation.CreatePropertyCondition(id, value));
        }
        private IUIAutomationCondition Contains(References refs, int id, string value)
        {
            return refs.Keep(automation.CreatePropertyConditionEx(id, value, PropertyConditionFlags.PropertyConditionFlags_MatchSubstring));
        }
        private IUIAutomationCondition And(References refs, params IUIAutomationCondition[] items)
        {
            return refs.Keep(automation.CreateAndConditionFromArray(items));
        }
        private IUIAutomationCondition Or(References refs, params IUIAutomationCondition[] items)
        {
            return refs.Keep(automation.CreateOrConditionFromArray(items));
        }
        private IUIAutomationCondition Any(References refs, int id, params string[] values)
        {
            return Or(refs, Array.ConvertAll(values, s => Equal(refs, id, s)));
        }

        public SurfaceObservation ReadForeground() { return Read(true); }
        public SurfaceObservation ReadSingleVisibleWindow() { return Read(false); }

        private SurfaceObservation Read(bool foregroundOnly)
        {
            CheckThread();
            if (disposed) throw new ObjectDisposedException("SurfaceReader");
            SurfaceStatus failure;
            try
            {
                IntPtr hwnd; HostProcess host;
                failure = FindHost(foregroundOnly, out hwnd, out host);
                if (failure == SurfaceStatus.Available)
                {
                    using (var refs = new References())
                    using (IndicatorWindows.PhysicalPixels.Enter())
                    {
                        var tree = new UiaTree(this, refs, hwnd, foregroundOnly);
                        var result = SurfaceProbe.Read(tree, hwnd, (uint)host.Pid, witness);
                        if (result.WindowHandle == IntPtr.Zero) return result;
                        tree.CheckTime();
                        IntPtr after; HostProcess afterHost;
                        if (FindHost(foregroundOnly, out after, out afterHost) == SurfaceStatus.Available &&
                            hwnd == after && HostWindows.SameProcess(host, afterHost)) return result;
                        failure = SurfaceStatus.SourceChanged;
                    }
                }
            }
            catch (COMException ex)
            {
                failure = ex.HResult == unchecked((int)0x80131505) || ex.HResult == unchecked((int)0x800705b4) ||
                    ex.HResult == unchecked((int)0x8001011f) ? SurfaceStatus.TimedOut :
                    ex.HResult == unchecked((int)0x80040201) ? SurfaceStatus.SourceChanged : SurfaceStatus.ProviderUnavailable;
            }
            catch (InvalidComObjectException) { failure = SurfaceStatus.ProviderUnavailable; }
            catch (TimeoutException) { failure = SurfaceStatus.TimedOut; }
            catch (System.ComponentModel.Win32Exception) { failure = SurfaceStatus.ProviderUnavailable; }
            witness.Clear();
            return SurfaceObservation.Missing(failure);
        }

        private sealed class UiaTree : SurfaceTree
        {
            private readonly SurfaceReader reader;
            private readonly References refs;
            private readonly IntPtr hwnd;
            private readonly bool foregroundOnly;
            private readonly Stopwatch elapsed = Stopwatch.StartNew();
            private readonly Dictionary<SurfaceNode, SurfaceNode> parents = new Dictionary<SurfaceNode, SurfaceNode>();
            private readonly SurfaceNode root;

            internal UiaTree(SurfaceReader reader, References refs, IntPtr hwnd, bool foregroundOnly)
            {
                this.reader = reader; this.refs = refs; this.hwnd = hwnd; this.foregroundOnly = foregroundOnly;
                root = Node(reader.automation.ElementFromHandleBuildCache(hwnd, reader.full), true);
                if (root == null) throw new COMException();
            }

            internal override SurfaceNode Root { get { return root; } }
            private void Time()
            {
                if (elapsed.ElapsedMilliseconds > 1800) throw new TimeoutException();
            }
            internal void CheckTime() { Time(); }

            private SurfaceNode Node(IUIAutomationElement value, bool detailed)
            {
                Time();
                if (refs.Keep(value) == null) return null;
                var r = value.CachedBoundingRectangle;
                var node = new SurfaceNode { Native = value, Type = value.CachedControlType, Role = value.CachedAriaRole,
                    Offscreen = value.CachedIsOffscreen != 0, Focusable = value.CachedIsKeyboardFocusable != 0,
                    Bounds = r.right > r.left && r.bottom > r.top ? Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom) : Rectangle.Empty };
                // Focusability alone misses custom pointer-only controls, including a nameless group exposing Invoke.
                if (node.Type == SurfaceProbe.Group || node.Type == SurfaceProbe.Pane || node.Type == SurfaceProbe.Custom || node.Type == 50021)
                    foreach (int pattern in ActionPatterns)
                    {
                        object present = value.GetCachedPropertyValue(pattern);
                        if (present is bool && (bool)present) { node.Actionable = true; break; }
                    }
                if (detailed)
                {
                    node.Css = value.CachedClassName; node.Id = value.CachedAutomationId;
                    node.Password = value.CachedIsPassword != 0; node.Aria = value.CachedAriaProperties;
                    object flag = value.GetCachedPropertyValue(DialogProperty); node.Dialog = flag is bool && (bool)flag;
                }
                return node;
            }

            internal override IList<SurfaceNode> Find(SurfaceNode scope, SurfaceQuery query, int maximum)
            {
                Time();
                bool details = query != SurfaceQuery.FooterGeometry && query != SurfaceQuery.TitleContents;
                var match = query == SurfaceQuery.MainControls ? reader.kinds : query == SurfaceQuery.RowMarkers ? reader.rowMarkers :
                    query == SurfaceQuery.HeaderMarkers ? reader.headerMarkers : reader.all;
                var elements = refs.Keep(scope.Native.FindAllBuildCache(Descendants, match, details ? reader.full : reader.geometry));
                int count = elements.Length;
                if (count > maximum) throw new SurfaceFailure(query == SurfaceQuery.FooterGeometry ? SurfaceStatus.NoSafePlacement :
                    query == SurfaceQuery.MainControls ? SurfaceStatus.Ambiguous : SurfaceStatus.AmbiguousCurrentTitle);
                var result = new List<SurfaceNode>(count);
                for (int i = 0; i < count; i++) result.Add(Node(elements.GetElement(i), details));
                return result;
            }

            internal override SurfaceNode Parent(SurfaceNode n)
            {
                Time(); SurfaceNode parent;
                if (!parents.TryGetValue(n, out parent))
                {
                    parent = Node(reader.walker.GetParentElementBuildCache(n.Native, reader.full), true);
                    parents[n] = parent;
                }
                return parent;
            }
            internal override bool Same(SurfaceNode a, SurfaceNode b)
            {
                Time();
                return a != null && b != null && (a == b || reader.automation.CompareElements(a.Native, b.Native) != 0);
            }
            internal override SurfaceNode Refresh(SurfaceNode n)
            {
                Time(); return Node(n.Native.BuildUpdatedCache(reader.full), true);
            }
            internal override SurfaceNode LabeledBy(SurfaceNode n)
            {
                Time();
                var label = refs.Keep(n.Native.CurrentLabeledBy);
                return label == null ? null : Node(label.BuildUpdatedCache(reader.full), true);
            }
            internal override bool ChatToolbar(SurfaceNode n)
            {
                Time(); return refs.Keep(n.Native.FindFirst(Element, reader.toolbars)) != null;
            }
            internal override bool ChatList(SurfaceNode n)
            {
                Time();
                if (SurfaceProbe.Known(n.Id, SurfaceProbe.ListIds)) return true;
                return SurfaceProbe.Known(n.Role, "navigation", "list", "tree", "listbox") &&
                    refs.Keep(n.Native.FindFirst(Element, reader.lists)) != null;
            }
            internal override int? RingPercent(SurfaceNode n)
            {
                Time();
                // Only exact known labels can reach the name cache. No other image/button name is returned.
                var matched = refs.Keep(n.Native.FindFirstBuildCache(Element, reader.ringNames, reader.ringName));
                if (matched != null) return SurfaceProbe.Percentage(matched.CachedName);
                if (n.Type != SurfaceProbe.Progress) return null;
                var meter = refs.Keep(n.Native.FindFirstBuildCache(Element, reader.meterNames, reader.range));
                return meter == null ? null : SurfaceProbe.RangePercentage((object)meter.GetCachedPropertyValueEx(30033, 1),
                    (object)meter.GetCachedPropertyValueEx(30049, 1), (object)meter.GetCachedPropertyValueEx(30050, 1),
                    (object)meter.GetCachedPropertyValueEx(30047, 1));
            }
            internal override string TitleText(SurfaceNode n)
            {
                Time(); return n.Native.CurrentName;
            }
            internal override string Stamp(SurfaceNode n)
            {
                Time(); int[] id = n.Native.GetRuntimeId();
                if (id == null || id.Length == 0 || id.Length > 32) return null;
                byte[] bytes = new byte[id.Length * sizeof(int)]; Buffer.BlockCopy(id, 0, bytes, 0, bytes.Length);
                using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            }
            internal override bool DisplaySpace(Rectangle ring, out Rectangle area, out float scale)
            {
                Rectangle client, work; IntPtr monitor; area = Rectangle.Empty;
                scale = IndicatorWindows.GetDpiForWindow(hwnd) / 96f;
                if (scale <= 0 || !IndicatorWindows.ClientBounds(hwnd, out client) ||
                    !IndicatorWindows.TryWorkArea(ring, out monitor, out work)) return false;
                area = Rectangle.Intersect(client, work);
                int inset = IndicatorGeometry.Px(2, scale); area.Inflate(-inset, -inset);
                return area.Width > 0 && area.Height > 0;
            }
            protected override SurfaceNode HitParent(SurfaceNode n)
            {
                Time(); return Node(reader.walker.GetParentElementBuildCache(n.Native, reader.geometry), false);
            }

            internal override bool BlankAt(Rectangle box, SurfaceNode footer)
            {
                // A background diagnostic cannot use a physical hit through another app. It never authorizes painting.
                if(SurfaceProbe.GeometryOnly(foregroundOnly,hwnd,HostWindows.GetForegroundWindow()))return true;
                var center = new Point(box.Left + box.Width / 2, box.Top + box.Height / 2);
                var points = new[] { center, box.Location, new Point(box.Right - 1, box.Top),
                    new Point(box.Left, box.Bottom - 1), new Point(box.Right - 1, box.Bottom - 1) };
                SurfaceNode first = null;
                foreach (var point in points)
                {
                    if (HostWindows.GetForegroundWindow() != hwnd ||
                        !IndicatorWindows.ContainsWindow(hwnd, IndicatorWindows.WindowFromPhysicalPoint(point))) return false;
                    var hit = Node(reader.automation.ElementFromPointBuildCache(new tagPOINT { x = point.X, y = point.Y }, reader.geometry), false);
                    // A control elsewhere in the conversation can share the host HWND and the same bounds.
                    // Prove the actual footer identity. Outer scroll/focus containers do not own this pixel.
                    if (hit == null || !SurfaceProbe.Plain(hit) || !hit.Bounds.Contains(point) ||
                        (!Same(hit, first) && !PlainHitInside(hit, footer))) return false;
                    if (first == null) first = hit;
                }
                return HostWindows.GetForegroundWindow() == hwnd &&
                    IndicatorWindows.ContainsWindow(hwnd, IndicatorWindows.WindowFromPhysicalPoint(center));
            }
        }

        private static SurfaceStatus FindHost(bool foregroundOnly, out IntPtr hwnd, out HostProcess process)
        {
            hwnd = IntPtr.Zero; process = null; IntPtr found = IntPtr.Zero; HostProcess selected = null;
            if (foregroundOnly)
            {
                found = HostWindows.GetForegroundWindow();
                if (!HostWindows.IsWindowVisible(found) || (selected = HostWindows.FromWindow(found)) == null)
                    return SurfaceStatus.NoForegroundHost;
                if (IndicatorWindows.GetWindow(found, 4) != IntPtr.Zero) return SurfaceStatus.Modal;
            }
            else
            {
                int count = 0;
                bool complete = HostWindows.EnumWindows(delegate(IntPtr h, IntPtr unused) {
                    if (!HostWindows.IsWindowVisible(h) || IndicatorWindows.GetWindow(h, 4) != IntPtr.Zero ||
                        (IndicatorWindows.GetWindowLong(h, -20) & IndicatorWindows.ExToolWindow) != 0) return true;
                    var candidate = HostWindows.FromWindow(h);
                    if (candidate != null) { count++; found = h; selected = candidate; }
                    return count < 2;
                }, IntPtr.Zero);
                if (count > 1) return SurfaceStatus.MultipleHostWindows;
                if (!complete || count != 1) return SurfaceStatus.NoForegroundHost;
            }
            int cloaked;
            if (HostWindows.IsIconic(found) || DwmGetWindowAttribute(found, 14, out cloaked, 4) != 0 || cloaked != 0)
                return SurfaceStatus.InactiveWindow;
            if (!HostWindows.IsWindowEnabled(found)) return SurfaceStatus.Modal;
            hwnd = found; process = selected; return SurfaceStatus.Available;
        }

        private void CheckThread()
        {
            if (ownerThread != Thread.CurrentThread.ManagedThreadId) throw new InvalidOperationException("Use the reader on its owning MTA thread.");
        }
        public void Dispose()
        {
            CheckThread();
            if (!disposed) { disposed = true; witness.Clear(); lifetime.Dispose(); }
        }

        private sealed class References : IDisposable
        {
            private readonly List<object> entries = new List<object>();
            internal T Keep<T>(T value) where T : class { if (value != null) entries.Add(value); return value; }
            public void Dispose()
            {
                for (int i = entries.Count - 1; i >= 0; i--) if (Marshal.IsComObject(entries[i])) Marshal.ReleaseComObject(entries[i]);
                entries.Clear();
            }
        }
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attr, out int value, int size);
    }
}
