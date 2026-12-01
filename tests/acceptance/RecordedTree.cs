using System;
using System.Collections.Generic;
using System.Drawing;
using DesktopMonitor.Nearby;

// This fixture models the narrow public accessibility queries made by the real selector.
// It supplies no old CSS fingerprint. It never creates an OS process, window, or package.
internal sealed class RecordedTree : SurfaceTree
{
    private readonly Dictionary<SurfaceNode, SurfaceNode> parents = new Dictionary<SurfaceNode, SurfaceNode>();
    private readonly List<SurfaceNode> main = new List<SurfaceNode>(), footerControls = new List<SurfaceNode>();
    private readonly Dictionary<SurfaceNode, string> imageLabels = new Dictionary<SurfaceNode, string>();
    private readonly SurfaceNode frame, row, label, list;
    private readonly string title, stamp;
    internal RecordedTree(string name, string selectedRow, int ringCount, int percent, bool legacy)
    {
        title = name; stamp = selectedRow;
        frame = Node(null, SurfaceProbe.Window, "window", null, new Rectangle(0, 0, 900, 650));
        list = Node(frame, SurfaceProbe.Group, "navigation", "thread-list", new Rectangle(10, 50, 180, 250));
        row = Node(list, SurfaceProbe.Link, "link", null, new Rectangle(15, 70, 150, 30));
        row.Aria = "current=page";
        label = Node(row, SurfaceProbe.Text, "text", "thread-row-title", new Rectangle(20, 75, 120, 18));
        var layout = Node(frame, SurfaceProbe.Group, "form", "chat-composer", new Rectangle(190, 400, 650, 122));
        var editor = Node(layout, SurfaceProbe.Edit, "textbox", null, new Rectangle(210, 405, 605, 52));
        editor.Focusable = true; editor.Aria = "multiline=true";
        if (legacy) { row.Css = SurfaceProbe.OldRow; layout.Css = SurfaceProbe.OldLayout; }
        else { row.Css = "row-css-changed"; editor.Css = "new-editor-build"; }
        var footer = Node(layout, SurfaceProbe.Group, "group", null, new Rectangle(202, 457, 615, 55));
        main.Add(editor); main.Add(row);
        // Extra decoration and an unrelated percentage button must not count as native rings.
        for (int i = 0; i < 3; i++)
        {
            var decoration = Node(footer, SurfaceProbe.Image, "img", null, new Rectangle(215 + 29 * i, 472, 15, 15));
            main.Add(decoration); footerControls.Add(decoration); imageLabels[decoration] = "unrelated image";
        }
        var unrelated = Node(footer, SurfaceProbe.Button, "button", null, new Rectangle(750, 467, 42, 29));
        main.Add(unrelated); footerControls.Add(unrelated); imageLabels[unrelated] = "20%";
        for (int i = 0; i < ringCount; i++)
        {
            var ring = Node(footer, legacy ? SurfaceProbe.Image : SurfaceProbe.Progress, legacy ? "img" : "progressbar", null,
                new Rectangle(440 + 42 * i, 472, 17, 17));
            main.Add(ring); footerControls.Add(ring); imageLabels[ring] = "Context usage: " + percent + "%";
        }
    }

    private SurfaceNode Node(SurfaceNode parent, int type, string role, string id, Rectangle bounds)
    {
        var value = new SurfaceNode { Type = type, Role = role, Id = id, Bounds = bounds };
        parents[value] = parent; return value;
    }
    internal override SurfaceNode Root { get { return frame; } }
    internal override IList<SurfaceNode> Find(SurfaceNode scope, SurfaceQuery query, int maximum)
    {
        if (query == SurfaceQuery.MainControls && scope == frame) return main;
        if (query == SurfaceQuery.RowMarkers && scope == row) return new[] { label };
        if (query == SurfaceQuery.FooterGeometry) return footerControls;
        return new SurfaceNode[0];
    }
    internal override SurfaceNode Parent(SurfaceNode n) { return parents[n]; }
    internal override bool Same(SurfaceNode a, SurfaceNode b) { return a == b; }
    internal override SurfaceNode Refresh(SurfaceNode n) { return n; }
    internal override SurfaceNode LabeledBy(SurfaceNode n) { return n == row ? label : null; }
    internal override bool ChatToolbar(SurfaceNode n) { return false; }
    internal override bool ChatList(SurfaceNode n) { return n == list && SurfaceProbe.Known(n.Id, SurfaceProbe.ListIds); }
    internal override int? RingPercent(SurfaceNode n)
    {
        string text; return imageLabels.TryGetValue(n, out text) ? SurfaceProbe.Percentage(text) : null;
    }
    internal override string TitleText(SurfaceNode n)
    {
        if (n != label) throw new InvalidOperationException("unproved title read");
        return title;
    }
    internal override string Stamp(SurfaceNode n) { return n == row ? stamp : null; }
    internal override bool DisplaySpace(Rectangle ring, out Rectangle bounds, out float scale)
    { bounds = frame.Bounds; scale = 1; return true; }
    internal override bool BlankAt(Rectangle candidate, SurfaceNode layout)
    { return layout.Bounds.Contains(candidate) && !footerControls.Exists(n => n.Bounds.IntersectsWith(candidate)); }
}
