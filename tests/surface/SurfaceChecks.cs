using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using DesktopMonitor.Nearby;

internal static class SurfaceChecks
{
    private static int assertions;
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        assertions++;
    }

    private sealed class Tree : SurfaceTree
    {
        internal readonly SurfaceNode Window, Doc, Layout, Form, Footer, Editor, Ring, FooterButton, Nav, Row, RowMark, RowLeaf,
            Banner, Toolbar, HeaderMark, HeaderLeaf;
        internal readonly List<SurfaceNode> Nodes = new List<SurfaceNode>();
        internal readonly Dictionary<SurfaceNode, SurfaceNode> ParentOf = new Dictionary<SurfaceNode, SurfaceNode>();
        internal readonly Dictionary<SurfaceNode, SurfaceNode> LabelOf = new Dictionary<SurfaceNode, SurfaceNode>();
        internal readonly Dictionary<SurfaceNode, SurfaceNode> Updated = new Dictionary<SurfaceNode, SurfaceNode>();
        internal readonly Dictionary<SurfaceNode, string> Names = new Dictionary<SurfaceNode, string>();
        internal readonly HashSet<SurfaceNode> PermittedText = new HashSet<SurfaceNode>();
        internal readonly Dictionary<SurfaceNode, int> TitleReads = new Dictionary<SurfaceNode, int>();
        internal readonly List<Rectangle> Occluders = new List<Rectangle>();
        internal Func<Rectangle, SurfaceNode> PointHit;
        internal double? RangeValue;
        internal SurfaceNode ChangedLeaf;
        internal float DpiScale = 1.25f;
        internal bool SpaceWorks = true, Reverse;
        internal int GeometryReads;

        internal Tree(bool old)
        {
            Window = Add(null, SurfaceProbe.Window, "window", 0, 0, 1100, 850);
            Doc = Add(Window, SurfaceProbe.Document, "document", 0, 0, 1100, 850);
            Layout = Add(Doc, SurfaceProbe.Group, "main", 200, 55, 900, 770);
            if (old) Layout.Css = SurfaceProbe.OldLayout;
            Form = Add(Layout, SurfaceProbe.Group, old ? "generic" : "form", 255, 563, 665, 115);
            if (!old) Form.Id = "chat-composer";
            Editor = Add(Form, SurfaceProbe.Edit, "textbox", 277, 576, 585, 39);
            Editor.Aria = "multiline=true"; Editor.Focusable = true; Editor.Css = old ? "ProseMirror" : "future-rich-editor";
            Footer = Add(Form, SurfaceProbe.Group, "group", 258, 625, 650, 47);
            Ring = Add(Footer, old ? SurfaceProbe.Image : SurfaceProbe.Progress, old ? "img" : "progressbar", 829, 639, 17, 17);
            Ring.Css = old ? "icon-xs inline-flex items-center justify-center align-middle text-codex-description" : "new-meter";
            Names[Ring] = old ? "上下文用量：43%" : "Context usage: 43%";
            FooterButton = Add(Footer, SurfaceProbe.Button, "button", 877, 631, 26, 31); FooterButton.Focusable = true;

            Nav = Add(Doc, SurfaceProbe.Group, "navigation", 0, 60, 191, 700);
            if (!old) Nav.Id = "chat-list";
            Row = Add(Nav, SurfaceProbe.Button, "button", 12, 140, 166, 34);
            Row.Aria = "current=page"; Row.Css = old ? SurfaceProbe.OldRow : "changed-row";
            RowMark = Add(Row, SurfaceProbe.Group, "generic", 19, 145, 120, 24);
            RowMark.Css = old ? SurfaceProbe.OldLabel : "new-row-label"; RowMark.Id = old ? "old-label-local-id" : "new-local-id";
            if (!old) LabelOf[Row] = RowMark;
            RowLeaf = Add(RowMark, SurfaceProbe.Text, "text", 21, 146, 93, 20);
            Title(RowLeaf, "Synthetic title");
            var appNav = Add(Doc, SurfaceProbe.Group, "navigation", 1, 18, 120, 38);
            var otherCurrent = Add(appNav, SurfaceProbe.Button, "button", 5, 24, 82, 23);
            otherCurrent.Aria = "current=page"; Names[otherCurrent] = "not a chat title";

            Banner = Add(Doc, SurfaceProbe.Group, "banner", 195, 1, 905, 52);
            Toolbar = Add(Banner, SurfaceProbe.Group, "toolbar", 240, 3, 790, 45);
            if (old) Names[Toolbar] = "聊天工具栏"; else Toolbar.Id = "conversation-toolbar";
            HeaderMark = Add(Toolbar, SurfaceProbe.Group, old ? "generic" : "heading", 278, 6, 320, 35);
            if (old) HeaderMark.Css = "min-w-0 text-conversation-title px-conversation-title-inline font-[510] min-h-token-button-composer content-center truncate leading-5";
            else HeaderMark.Id = "conversation-title";
            HeaderLeaf = Add(HeaderMark, SurfaceProbe.Text, "text", 282, 7, 189, 25);
            Title(HeaderLeaf, "Synthetic title");
        }

        internal SurfaceNode Add(SurfaceNode parent, int kind, string role, int x, int y, int w, int h)
        {
            var n = new SurfaceNode { Type = kind, Role = role, Bounds = new Rectangle(x, y, w, h) };
            Nodes.Add(n); if (parent != null) ParentOf[n] = parent;
            return n;
        }
        internal SurfaceNode Group(SurfaceNode parent, Rectangle box)
        {
            return Add(parent, SurfaceProbe.Group, "group", box.X, box.Y, box.Width, box.Height);
        }
        internal void Title(SurfaceNode n, string value) { Names[n] = value; PermittedText.Add(n); }
        internal string Label(SurfaceNode n) { string value; return Names.TryGetValue(n, out value) ? value : null; }
        internal override SurfaceNode Root { get { return Window; } }
        internal override SurfaceNode Parent(SurfaceNode n) { SurfaceNode p; return ParentOf.TryGetValue(n, out p) ? p : null; }
        internal override bool Same(SurfaceNode a, SurfaceNode b) { return a != null && a == b; }
        internal override SurfaceNode Refresh(SurfaceNode n) { SurfaceNode value; return Updated.TryGetValue(n, out value) ? value : n; }
        internal override SurfaceNode LabeledBy(SurfaceNode n) { SurfaceNode value; return LabelOf.TryGetValue(n, out value) ? value : null; }
        internal override string Stamp(SurfaceNode n) { return "fixture-" + Nodes.IndexOf(n); }
        internal override bool ChatToolbar(SurfaceNode n)
        {
            return SurfaceProbe.Known(n.Id, SurfaceProbe.ToolbarIds) || SurfaceProbe.Known(Label(n), "Chat toolbar", "聊天工具栏");
        }
        internal override bool ChatList(SurfaceNode n)
        {
            return SurfaceProbe.Known(n.Id, SurfaceProbe.ListIds) ||
                SurfaceProbe.Known(n.Role, "navigation", "list") && SurfaceProbe.Known(Label(n), "Chat list", "聊天列表");
        }
        internal override int? RingPercent(SurfaceNode n)
        {
            if (n == Ring && n.Type == SurfaceProbe.Progress && SurfaceProbe.Known(Label(n), SurfaceProbe.MeterNames))
                return SurfaceProbe.RangePercentage(RangeValue.HasValue, 0d, 100d, RangeValue);
            return SurfaceProbe.Percentage(Label(n));
        }
        internal override string TitleText(SurfaceNode leaf)
        {
            if (!PermittedText.Contains(leaf)) throw new InvalidOperationException("Attempted to read an unproven name.");
            int count; TitleReads.TryGetValue(leaf, out count); TitleReads[leaf] = count + 1;
            return leaf == ChangedLeaf && count > 0 ? "Synthetic switch" : Label(leaf);
        }
        internal override bool DisplaySpace(Rectangle ring, out Rectangle area, out float scale)
        {
            area = Window.Bounds; scale = DpiScale;
            int inset = IndicatorGeometry.Px(2, scale); area.Inflate(-inset, -inset);
            return SpaceWorks;
        }
        internal override bool BlankAt(Rectangle candidate, SurfaceNode scope)
        {
            if (Occluders.Exists(r => r.IntersectsWith(candidate))) return false;
            var center = new Point(candidate.Left + candidate.Width / 2, candidate.Top + candidate.Height / 2);
            var hit = PointHit == null ? (Footer.Bounds.Contains(center) ? Footer : Form) : PointHit(candidate);
            return PlainHitInside(hit, scope);
        }
        private bool Under(SurfaceNode node, SurfaceNode scope)
        {
            for (var up = Parent(node); up != null; up = Parent(up)) if (up == scope) return true;
            return false;
        }
        internal override IList<SurfaceNode> Find(SurfaceNode scope, SurfaceQuery query, int maximum)
        {
            if (query == SurfaceQuery.FooterGeometry)
            {
                GeometryReads++;
                if (scope == Window || scope == Doc || scope == Layout) throw new InvalidOperationException("Geometry crossed into transcript.");
            }
            var nodes = Nodes.Where(n => Under(n, scope));
            switch (query)
            {
                case SurfaceQuery.MainControls:
                    nodes = nodes.Where(n => n.Role == "textbox" ||
                        SurfaceProbe.Flag(n.Aria, "current=page") || n.Role == "toolbar" && ChatToolbar(n) ||
                        SurfaceProbe.RingControl(n) && RingPercent(n).HasValue || n.Dialog ||
                        SurfaceProbe.Known(n.Role, "dialog", "alertdialog") || SurfaceProbe.Flag(n.Aria, "modal=true")); break;
                case SurfaceQuery.HeaderMarkers:
                    nodes = nodes.Where(n => SurfaceProbe.Token(n.Css, "text-conversation-title") || SurfaceProbe.Known(n.Id, SurfaceProbe.HeaderIds)); break;
                case SurfaceQuery.RowMarkers:
                    nodes = nodes.Where(n => SurfaceProbe.Token(n.Css, SurfaceProbe.OldLabel) || SurfaceProbe.Known(n.Id, SurfaceProbe.RowIds)); break;
            }
            var result = nodes.ToList(); if (Reverse) result.Reverse();
            if (result.Count > maximum) throw new SurfaceFailure(query == SurfaceQuery.FooterGeometry ? SurfaceStatus.NoSafePlacement :
                query == SurfaceQuery.MainControls ? SurfaceStatus.Ambiguous : SurfaceStatus.AmbiguousCurrentTitle);
            return result;
        }
        internal SurfaceObservation Read(SurfaceWitness witness = null)
        {
            return SurfaceProbe.Read(this, new IntPtr(19), 101, witness ?? new SurfaceWitness());
        }
    }

    private static void Missing(Tree tree, SurfaceStatus expected, string reason)
    {
        var view = tree.Read();
        Check(view.Status == expected, reason + " status (" + view.Status + ")");
        Check(view.WindowHandle == IntPtr.Zero && view.ProcessId == 0 && view.ComposerBounds.IsEmpty && view.RingBounds.IsEmpty &&
            !view.RingPercent.HasValue && !view.HasTitle && view.CurrentRowStamp == null && view.AllowedSides == 0 &&
            view.ProtectedBounds.Length == 0 && view.VerifiedSideBounds.All(x => x.IsEmpty), reason + " carries no drawable or title");
    }

    private static void OnlyAnchor(SurfaceObservation view, Tree tree, string reason)
    {
        Check(view.Status == SurfaceStatus.NoCurrentRow && view.WindowHandle != IntPtr.Zero && view.ProcessId != 0 &&
            view.ComposerBounds == tree.Editor.Bounds && view.RingBounds == tree.Ring.Bounds, reason + " keeps only verified host geometry");
        Check(!view.HasTitle && !view.TitleMatches("Synthetic title") && !view.RingPercent.HasValue && view.CurrentRowStamp == null &&
            !view.UsedHeaderWithoutRow, reason + " has no prior identity or numbers");
        Check(view.AllowedSides != 0 && view.VerifiedSideBounds.Any(x => !x.IsEmpty) &&
            view.ProtectedBounds.Contains(tree.Editor.Bounds) && view.ProtectedBounds.Contains(tree.Ring.Bounds),
            reason + " keeps actual placement evidence for the waiting glyph");
    }

    private static void Identity()
    {
        const string pkg = "OpenAI.Codex_319.45.600.7_arm64__2p2nqsd0c76g0", root = @"R:\MSIX\new-location";
        const string entry = @"desktop\RenamedCodex.exe", image = root + @"\" + entry;
        string version;
        Check(HostIdentity.TryMatch(HostIdentity.Family, pkg, 0, HostIdentity.AppId, root, entry, image, out version) &&
            version == "319.45.600.7", "unseen version, CPU, changed registered name and install drive");
        Check(HostIdentity.TryMatch(HostIdentity.Family, pkg, HostIdentity.NoApplication, null, root, entry, image, out version),
            "full-trust process explicitly lacks AUMID, other OS proof agrees");
        Check(HostIdentity.TryMatch(HostIdentity.Family, pkg, 0, HostIdentity.AppId, @"\\?\" + root, entry.Replace('\\', '/'), image, out version),
            "registered extended path and XML separators");
        const string alternateRoot = @"T:\RegisteredVolume\current"; string alternateImage = Path.Combine(alternateRoot, entry);
        int objects = 0;
        Check(HostIdentity.TryMatchRegistered(HostIdentity.Family, pkg, 0, HostIdentity.AppId, root, entry, alternateImage,
            delegate(string expected, string actual, bool directory) {
                objects++;
                return directory ? expected == root && actual == alternateRoot : expected == image && actual == alternateImage;
            }, out version) && objects == 2, "both directory and image identities checked across a registered volume alias");
        Check(!HostIdentity.TryMatchRegistered(HostIdentity.Family, pkg, 0, HostIdentity.AppId, root, entry, alternateImage,
            (expected, actual, directory) => !directory, out version), "an outside hard link to the same executable fails the root proof");
        Check(!HostIdentity.TryMatchRegistered(HostIdentity.Family, pkg, 0, HostIdentity.AppId, root, entry, alternateImage,
            (expected, actual, directory) => directory, out version), "second executable with a familiar name fails the file proof");
        Check(!HostIdentity.TryMatchRegistered(HostIdentity.Family, pkg, 0, HostIdentity.AppId, root, entry,
            alternateRoot + @"\other\RenamedCodex.exe", (expected, actual, directory) => true, out version),
            "an unregistered relative entry cannot initiate alias verification");
        var rejected = new[] {
            new[] { "Other.Codex_2p2nqsd0c76g0", pkg, "0", HostIdentity.AppId, root, entry, image },
            new[] { HostIdentity.Family, pkg.Replace("2p2nqsd0c76g0", "4badpublisher"), "0", HostIdentity.AppId, root, entry, image },
            new[] { HostIdentity.Family, pkg.Replace("OpenAI.Codex", "OpenAI.CodexPreview"), "0", HostIdentity.AppId, root, entry, image },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.Family + "!Tool", root, entry, image },
            new[] { HostIdentity.Family, pkg, "5", null, root, entry, image },
            new[] { HostIdentity.Family, pkg, "15703", HostIdentity.AppId, root, entry, image },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.AppId, null, entry, image },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.AppId, root, entry, @"C:\Temp\desktop\RenamedCodex.exe" },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.AppId, root, entry, root + @"-copy\" + entry },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.AppId, root, entry, root + @"\app\ChatGPT.exe" },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.AppId, root, entry, root + @"\..\new-location\" + entry },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.AppId, root, image, image },
            new[] { HostIdentity.Family, pkg, "0", HostIdentity.AppId, root, @"..\outside.exe", image },
            new[] { HostIdentity.Family, pkg.Replace("319.45.600.7", "70000.1.0.5"), "0", HostIdentity.AppId, root, entry, image },
            new[] { HostIdentity.Family, pkg.Replace("319.45.600.7", "bad.version"), "0", HostIdentity.AppId, root, entry, image },
            new[] { null, null, "15703", null, root, entry, image },
        };
        int i = 0;
        foreach (var test in rejected)
            Check(!HostIdentity.TryMatch(test[0], test[1], Int32.Parse(test[2]), test[3], test[4], test[5], test[6], out version) &&
                version == null, "reject invalid package or image evidence " + ++i);
        string xml = "<Package xmlns='http://schemas.microsoft.com/appx/manifest/foundation/windows10'><Identity Name='OpenAI.Codex' " +
            "Publisher='CN=Fixture' Version='319.45.600.7'/><Applications><Application Id='App' Executable='desktop/RenamedCodex.exe'/>" +
            "<Application Id='Other' Executable='tools/Worker.exe'/></Applications></Package>";
        Func<string, string> parsed = source => {
            using (var s = new MemoryStream(Encoding.UTF8.GetBytes(source))) return HostIdentity.ManifestEntry(s, "319.45.600.7");
        };
        Check(parsed(xml) == entry, "registered entry obtained independently from executable path");
        foreach (string invalid in new[] { xml.Replace("Id='Other'", "Id='App'"), xml.Replace("Id='App'", "Id='Other'"),
                xml.Replace("OpenAI.Codex", "Other.App"), xml.Replace("319.45.600.7", "2.0.0.0"),
                xml.Replace("desktop/RenamedCodex.exe", "../escape.exe"), xml.Replace("desktop/RenamedCodex.exe", "R:/foreign.exe") })
            Check(parsed(invalid) == null, "invalid or nonunique manifest declaration");
        bool refused = false;
        try { parsed("<!DOCTYPE Package [<!ENTITY a 'fixture'>]>" + xml); } catch (XmlException) { refused = true; }
        Check(refused, "no DTD resolution from manifest");
    }

    private static void ValidLayouts()
    {
        foreach (bool old in new[] { true, false })
        {
            var t = new Tree(old); var witness = new SurfaceWitness(); var first = t.Read(witness);
            Check(first.Status == SurfaceStatus.Available && first.HasTitle && first.TitleMatches("Synthetic title") &&
                !first.TitleMatches("synthetic title") && first.RingPercent == 43 && !first.UsedHeaderWithoutRow, "original and changed controls");
            Check(first.CurrentRowStamp != null && (first.AllowedSides & 1) == 1 && first.VerifiedSideBounds[0].Right == first.RingBounds.Left - 4 &&
                first.VerifiedSideBounds[0].Size == new Size(20, 20), "125% left 16 DIP icon and 3 DIP gap");
            Check(first.ProtectedBounds.Contains(t.Editor.Bounds) && first.ProtectedBounds.Contains(t.Ring.Bounds), "occupied controls included");
            Check(t.GeometryReads == 1 && t.TitleReads.Count == 2 && t.TitleReads.All(p => p.Value == 2), "only selected row and chat header names read and rechecked");
            t.Reverse = true;
            t.Editor.Css = "replacement"; t.Ring.Css = "decorative new class"; t.Form.Css = "extra style";
            t.HeaderMark.Css = "restyled text-conversation-title"; t.Add(t.HeaderMark, SurfaceProbe.Image, "img", 480, 9, 13, 13);
            var next = t.Read(witness);
            Check(next.Status == SurfaceStatus.Available && next.CurrentRowStamp == first.CurrentRowStamp && next.RingPercent == 43,
                "reordering/changing CSS, adding title decoration and reversing tree order");
            t.Row.Offscreen = true;
            var header = t.Read(witness);
            Check(header.Status == SurfaceStatus.Available && header.UsedHeaderWithoutRow && header.CurrentRowStamp == first.CurrentRowStamp,
                "explicit matching header remains the same witness when sidebar disappears");
        }
        var semantic = new Tree(false);
        semantic.Form.Id = null; semantic.Nav.Id = null; semantic.Names[semantic.Nav] = "聊天列表"; semantic.Names[semantic.Toolbar] = "Chat toolbar";
        Check(semantic.Read().Status == SurfaceStatus.Available, "common semantic form and named chat list survive purely decorative changes");
        var range = new Tree(false); range.Editor.Type = SurfaceProbe.Custom; range.Names[range.Ring] = "Context usage"; range.RangeValue = 49;
        var progress = range.Read();
        Check(progress.Status == SurfaceStatus.Available && progress.RingPercent == 49,
            "custom textbox, independently named UIA progress control with explicit 0..100 integer range");
        foreach (var bad in new object[][] { new object[] { false, 0d, 100d, 49d }, new object[] { true, 0d, 1d, .49d },
            new object[] { true, 0d, 100d, 49.4d }, new object[] { true, null, 100d, 49d },
            new object[] { true, 0d, 100d, 107d }, new object[] { true, 0d, 100d, double.NaN } })
            Check(!SurfaceProbe.RangePercentage(bad[0], bad[1], bad[2], bad[3]).HasValue, "ambiguous/invalid range");
        var withoutRow = new Tree(false); withoutRow.LabelOf.Clear();
        var oneHeader = withoutRow.Read();
        Check(oneHeader.Status == SurfaceStatus.Available && oneHeader.UsedHeaderWithoutRow, "unreadable row never authenticates a header-only title");
        foreach (int p in new[] { 0, 1, 9, 77, 100 })
            foreach (string format in new[] { "上下文用量：{0}%", "Context usage: {0}%" })
                Check(SurfaceProbe.Percentage(String.Format(format, p)) == p, "strict percentage " + p);
        foreach (string value in new[] { null, "", "Context usage: -1%", "Context usage: 101%", "Context usage: 01%", "Context usage: 2% used",
            "Other Context usage: 22%", "Context usage: ٢%", "Context usage: 50.0%" })
            Check(!SurfaceProbe.Percentage(value).HasValue, "malformed percentage");
    }

    private static void MissingAndConflicts()
    {
        Tree t = new Tree(false); t.Editor.Password = true; Missing(t, SurfaceStatus.NoComposer, "password field");
        t = new Tree(false); t.Editor.Aria = "multiline=false"; Missing(t, SurfaceStatus.NoComposer, "single-line draft or search");
        t = new Tree(false); t.Editor.Aria += ";readonly=true"; Missing(t, SurfaceStatus.NoComposer, "readonly composer");
        t = new Tree(false); t.Ring.Offscreen = true; Missing(t, SurfaceStatus.NoContextRing, "no visible ring");
        t = new Tree(false); t.Names[t.Ring] = "43%"; Missing(t, SurfaceStatus.NoContextRing, "unqualified percentage");
        t = new Tree(false); var extra = t.Add(t.Footer, SurfaceProbe.Image, "img", 360, 638, 16, 16);
        t.Names[extra] = "上下文用量：43%"; Missing(t, SurfaceStatus.AmbiguousContextRing, "two native-label rings");
        t = new Tree(false); extra = t.Add(t.Form, SurfaceProbe.Edit, "textbox", 270, 540, 300, 33);
        extra.Focusable = true; extra.Aria = "multiline=true"; Missing(t, SurfaceStatus.AmbiguousComposer, "two editors");
        t = new Tree(false); t.Row.Offscreen = true; t.Toolbar.Offscreen = true;
        OnlyAnchor(t.Read(), t, "no current row or header");
        t.Occluders.Add(new Rectangle(788, 594, 115, 100));
        Missing(t, SurfaceStatus.NoSafePlacement, "no title and no independently safe slot");
        t = new Tree(false); var witness = new SurfaceWitness(); var was = t.Read(witness);
        t.Row.Offscreen = true; t.Toolbar.Offscreen = true;
        OnlyAnchor(t.Read(witness), t, "title evidence disappears during monitoring");
        t.Toolbar.Offscreen = false; t.Names[t.HeaderLeaf] = "New fixture title";
        var recovered = t.Read(witness);
        Check(was.TitleMatches("Synthetic title") && recovered.Status == SurfaceStatus.Available &&
            recovered.UsedHeaderWithoutRow && recovered.TitleMatches("New fixture title") && !recovered.TitleMatches("Synthetic title") &&
            recovered.CurrentRowStamp != was.CurrentRowStamp && recovered.RingPercent == 43, "fresh independent heading recovers after partial observation");
        t = new Tree(false); extra = t.Add(t.Nav, SurfaceProbe.Link, "link", 12, 200, 160, 32);
        extra.Aria = "current=page"; Missing(t, SurfaceStatus.AmbiguousCurrentTitle, "two current conversation entries");
        t = new Tree(false); t.Names[t.HeaderLeaf] = "Other synthetic title"; Missing(t, SurfaceStatus.SourceChanged, "header and row conflict");
        t = new Tree(false); t.ChangedLeaf = t.RowLeaf; Missing(t, SurfaceStatus.SourceChanged, "row changes during observation");
        t = new Tree(false); t.LabelOf[t.Row] = t.HeaderLeaf;
        Missing(t, SurfaceStatus.AmbiguousCurrentTitle, "row label relationship escapes its row");
        t = new Tree(false); t.Add(t.HeaderMark, SurfaceProbe.Text, "text", 434, 10, 80, 20);
        Missing(t, SurfaceStatus.AmbiguousCurrentTitle, "unmarked secondary text in title");
        t = new Tree(false); t.Add(t.Doc, SurfaceProbe.Group, "alertdialog", 335, 340, 300, 150);
        Missing(t, SurfaceStatus.Modal, "alertdialog"); Check(t.TitleReads.Count == 0, "modal blocks all title reads");
        t = new Tree(false); t.Add(t.Doc, SurfaceProbe.Group, "", 300, 300, 220, 140).Dialog = true;
        Missing(t, SurfaceStatus.Modal, "native IsDialog");
        t = new Tree(false); t.Add(t.Doc, SurfaceProbe.Group, "group", 300, 300, 220, 140).Aria = "modal=true";
        Missing(t, SurfaceStatus.Modal, "ARIA modal");
        t = new Tree(false); t.Add(t.Doc, SurfaceProbe.Group, "dialog", 0, 0, 0, 0);
        Missing(t, SurfaceStatus.Modal, "declared modal whose geometry has not settled");
        t = new Tree(false); t.Ring.Bounds = new Rectangle(t.Editor.Bounds.Left + 10, t.Editor.Bounds.Top + 3, 16, 16);
        Missing(t, SurfaceStatus.ConflictingGeometry, "ring inside editor");
        t = new Tree(false); t.Ring.Bounds = new Rectangle(810, 150, 16, 16);
        Missing(t, SurfaceStatus.ConflictingGeometry, "distant ring");
        t = new Tree(false); t.ParentOf[t.Footer] = t.Doc;
        Missing(t, SurfaceStatus.ConflictingGeometry, "different input and ring owners");
        t = new Tree(false); t.ParentOf[t.Ring] = t.Add(t.Form, SurfaceProbe.Group, "article", 820, 630, 60, 32);
        Missing(t, SurfaceStatus.ConflictingGeometry, "a transcript image using the native label");
        t = new Tree(false); t.SpaceWorks = false; Missing(t, SurfaceStatus.ConflictingGeometry, "display space unavailable");
        t = new Tree(false); t.Add(t.Footer, SurfaceProbe.Button, "button", 795, 625, 33, 47);
        var alternate = t.Read(); Check(alternate.Status == SurfaceStatus.Available && (alternate.AllowedSides & 1) == 0 &&
            (alternate.AllowedSides & 2) != 0, "genuinely occupied left side selects verified right side");
        t = new Tree(false); t.Add(t.Footer, SurfaceProbe.Button, "button", 787, 602, 95, 88);
        Missing(t, SurfaceStatus.NoSafePlacement, "all four sides occupied");
        t = new Tree(false); t.Add(t.Footer, SurfaceProbe.Text, "text", 787, 602, 95, 88);
        Missing(t, SurfaceStatus.NoSafePlacement, "static native text also protected");
        t = new Tree(false); t.Add(t.Footer, SurfaceProbe.Custom, "generic", 787, 602, 95, 88).Actionable = true;
        Missing(t, SurfaceStatus.NoSafePlacement, "a nonfocusable custom Invoke/Value/Toggle control cannot be classified blank");
        t = new Tree(false); t.Occluders.Add(new Rectangle(788, 594, 115, 100));
        Missing(t, SurfaceStatus.NoSafePlacement, "floating sibling or external window hit over otherwise empty footer");
        t = new Tree(false); extra = t.Add(t.Form, SurfaceProbe.Button, "button", 405, 618, 28, 15);
        Check(t.Read().ProtectedBounds.Contains(extra.Bounds), "control outside footer but inside verified composer protects card too");
        t = new Tree(false);
        var icon = t.Add(t.HeaderMark, SurfaceProbe.Image, "img", 478, 8, 18, 18);
        t.Names[t.Add(icon, SurfaceProbe.Text, "text", 479, 9, 10, 10)] = "Never read decorative text";
        Check(t.Read().Status == SurfaceStatus.Available && t.TitleReads.Count == 2, "decorative image text is excluded from title");
        t = new Tree(false);
        for (int i = 0; i < 195; i++) t.Add(t.Footer, SurfaceProbe.Group, "generic", 300, 630, 16, 16);
        Missing(t, SurfaceStatus.NoSafePlacement, "oversized local subtree cannot establish empty space");
        t = new Tree(false); t.Updated[t.Ring] = new SurfaceNode { Type = SurfaceProbe.Progress, Role = "progressbar", Bounds = new Rectangle(840, 639, 17, 17) };
        Missing(t, SurfaceStatus.SourceChanged, "ring moves during sample");
        t = new Tree(false); t.Row.Aria = null; t.HeaderMark.Id = null;
        // Ordinary body content can equal a title and percentage without entering title access.
        var content = t.Add(t.Layout, SurfaceProbe.Group, "article", 300, 200, 400, 90);
        t.Names[t.Add(content, SurfaceProbe.Text, "text", 310, 205, 300, 50)] = "Synthetic title";
        OnlyAnchor(t.Read(), t, "body and unrelated text cannot act as a title");
        Check(t.TitleReads.Count == 0, "body text never fetched");
        t = new Tree(true); var article = t.Add(t.Layout, SurfaceProbe.Group, "article", 250, 130, 370, 164);
        t.ParentOf[t.Row] = article; t.ParentOf[t.Banner] = article;
        OnlyAnchor(t.Read(), t, "even a marked row or chat toolbar inside transcript cannot name the active thread");
        Check(t.TitleReads.Count == 0, "transcript lookalikes never reach title name access");
    }

    private static void ForegroundFooterHits()
    {
        // 125% DPI and physical bounds from the Codex layout that hid the badge. Only the left slot is clear.
        var footerBounds = new Rectangle(423, 1237, 837, 123);
        var left = new Rectangle(966, 1322, 20, 20);
        foreach (bool compact in new[] { false, true })
        {
            var t = new Tree(true);
            t.Window.Bounds = t.Doc.Bounds = new Rectangle(0, 0, 1280, 1380);
            t.Layout.Bounds = new Rectangle(403, 112, 877, 1268); t.Layout.Role = "group";
            var region = t.Group(t.Layout, t.Layout.Bounds); region.Role = "region"; region.Focusable = true;
            var outer = t.Group(region, compact ? new Rectangle(403, 1210, 877, 158) : new Rectangle(403, 1197, 877, 183));
            var action = t.Group(outer, compact ? new Rectangle(423, 1210, 837, 150) : new Rectangle(423, 1197, 837, 163));
            action.Actionable = true;
            t.ParentOf[t.Form] = action;
            t.Form.Bounds = t.Footer.Bounds = footerBounds;
            var inner = t.Group(t.Footer, footerBounds);
            t.ParentOf[t.Ring] = t.ParentOf[t.Editor] = t.ParentOf[t.FooterButton] = inner;
            t.Ring.Bounds = new Rectangle(990, 1322, 21, 21);
            t.Editor.Bounds = new Rectangle(438, 1255, 807, 50);
            t.FooterButton.Bounds = new Rectangle(1015, 1315, 155, 35);
            var blank = t.Group(inner, left);
            t.PointHit = box => blank;
            string size = compact ? "compact" : "tall";

            Check(t.PlainHitInside(blank, t.Form) && !t.PlainHitInside(blank, t.Layout),
                size + " shell has a plain path inside the composer and an actionable ancestor outside it");
            var view = t.Read();
            Check(view.Status == SurfaceStatus.Available && view.AllowedSides == 1 && view.VerifiedSideBounds[0] == left &&
                view.VerifiedSideBounds.Skip(1).All(r => r.IsEmpty), size + " shell exposes exactly the original ring's left slot: " + view.Status);
            Check(view.ProtectedBounds.Contains(t.Ring.Bounds) && view.ProtectedBounds.Contains(t.Editor.Bounds) &&
                view.ProtectedBounds.Contains(t.FooterButton.Bounds), size + " shell preserves the ring, editor and adjacent button footprints");

            t.PointHit = box => outer;
            Missing(t, SurfaceStatus.NoSafePlacement, size + " shell rejects a coarse hit on the outer plain wrapper");
            t.PointHit = box => t.Layout;
            Missing(t, SurfaceStatus.NoSafePlacement, size + " shell rejects a coarse hit on the whole chat layout");
            if (compact)
            {
                // The ring's footer still encloses the editor rectangle. A sibling with identical bounds owns the editor.
                var editorBranch = t.Group(action, footerBounds);
                t.ParentOf[t.Editor] = editorBranch;
                t.PointHit = box => blank;
                Missing(t, SurfaceStatus.NoSafePlacement,
                    "the ring-only branch cannot exclude the actionable ancestor shared with the editor in an equal-size sibling");
                continue;
            }

            var sibling = t.Group(t.Layout, left);
            t.PointHit = box => sibling;
            Missing(t, SurfaceStatus.NoSafePlacement, "a plain floating sibling on the same window covers the slot");
            var lookalike = t.Group(outer, footerBounds);
            t.PointHit = box => lookalike;
            Missing(t, SurfaceStatus.NoSafePlacement, "a different plain element has the exact same bounds as the verified footer");
            Check(!t.PlainHitInside(action, action) && !t.PlainHitInside(blank, action),
                "an actionable scope cannot certify itself or a plain descendant");

            // This pointer-only control appeared at hit-test time, after collection of the footer rectangles.
            var control = t.Group(inner, left); control.Actionable = true; t.Nodes.Remove(control);
            var decoration = t.Group(control, left);
            t.PointHit = box => control;
            Missing(t, SurfaceStatus.NoSafePlacement, "a late pointer-only control occupies the candidate");
            t.PointHit = box => decoration;
            Missing(t, SurfaceStatus.NoSafePlacement, "a plain hit below a late pointer-only control stays protected");
            t.PointHit = box => null;
            Missing(t, SurfaceStatus.NoSafePlacement, "the point provider supplied no element");

            var deep = inner;
            for (int i = 0; i < 26; ++i) deep = t.Group(deep, left);
            Check(!t.PlainHitInside(deep, inner), "a distant ancestor cannot satisfy the bounded point proof");
        }
    }

    [MTAThread] private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--own-process-identity")
            {
                using (var own = Process.GetCurrentProcess())
                    Check(HostIdentity.FromPid(own.Id) == null, "a real fixture process with a matching app-looking name and directory was accepted");
                Console.WriteLine("PASS real lookalike process rejected"); return 0;
            }
            if (args.Length == 3 && args[0] == "--read-fixture-alias")
            {
                string root = Path.GetFullPath(args[1]), alias = Path.GetFullPath(args[2]);
                Check(HostIdentity.SameRegisteredObject(root, alias, true), "fixture alias root ID");
                Check(HostIdentity.SameRegisteredObject(Path.Combine(root, "Fixture.exe"), Path.Combine(alias, "Fixture.exe"), false),
                    "fixture alias executable ID");
                Check(!HostIdentity.SameRegisteredObject(Path.Combine(root, "Fixture.exe"), Path.Combine(alias, "Other.exe"), false),
                    "different file in same directory");
                Console.WriteLine("PASS {0} native directory/file identity assertions", assertions); return 0;
            }
            // Construct the real COM conditions and cache requests, without binding to a desktop element.
            using (var reader = new SurfaceReader()) { Check(reader != null, "Windows UIA query construction"); }
            Check(HostIdentity.LastObservedVersion == null && !HostIdentity.ObservedFamilyStillAlive(),
                "family diagnostic begins unknown in a new process and cannot authorize drawing");
            Identity(); ForegroundFooterHits(); ValidLayouts(); MissingAndConflicts();
            var a=new IntPtr(111);var b=new IntPtr(222);
            Check(!SurfaceProbe.GeometryOnly(true,a,a),"active presenter requires actual physical hit tests");
            Check(SurfaceProbe.GeometryOnly(false,a,b),"background read-only diagnostic may inspect geometry alone");
            bool withdrew=false;
            try { SurfaceProbe.GeometryOnly(true,a,b); } catch(SurfaceFailure loss) {withdrew=loss.Status==SurfaceStatus.InactiveWindow;}
            Check(withdrew,"loss of foreground during a presenter's geometry probe cannot authorize a future placement");
            Console.WriteLine("PASS {0} synthetic package identity and accessibility assertions", assertions); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
