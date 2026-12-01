using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace DesktopMonitor
{
    // The same validated graph drives both attribution and demand for local files. A reference to
    // an existing agent, a shared session_id, a fork, a path or a timestamp never creates a child.
    internal sealed class AgentReasoningGraph
    {
        internal sealed class Node
        {
            internal string Id, Parent, DeclaredRoot;
            internal SessionData Session;
            internal bool Ambiguous, HeaderParent, ClaimsRoot, Duplicate, Internal;
            internal readonly HashSet<string> Claims = new HashSet<string>(StringComparer.Ordinal);
            internal readonly List<Node> Children = new List<Node>();
        }

        internal sealed class Branch
        {
            internal Node Node;
            internal int Depth;
        }

        internal sealed class Family
        {
            internal readonly List<Branch> Branches = new List<Branch>();
            internal int Disputed;
            internal bool Limited;
        }

        private static readonly ConditionalWeakTable<MonitorFrame, AgentReasoningGraph> Cache =
            new ConditionalWeakTable<MonitorFrame, AgentReasoningGraph>();
        private readonly Dictionary<string,Node> nodes = new Dictionary<string,Node>(StringComparer.Ordinal);
        private readonly Dictionary<string,List<Node>> disputed = new Dictionary<string,List<Node>>(StringComparer.Ordinal);
        private static readonly AgentEvidencePoint[] NoEvidence = new AgentEvidencePoint[0];

        internal static AgentReasoningGraph For(MonitorFrame frame, SessionData selected)
        {
            if (frame == null) return new AgentReasoningGraph(new[] { selected });
            var graph = Cache.GetValue(frame, delegate(MonitorFrame f) { return new AgentReasoningGraph(f.Sessions); });
            string id = selected == null ? null : J.Id(selected.Id);
            Node node;
            if (id == null || (graph.nodes.TryGetValue(id, out node) && node.Session == selected)) return graph;
            var joined = new List<SessionData>(frame.Sessions ?? new SessionData[0]);
            joined.Add(selected);
            return new AgentReasoningGraph(joined);
        }

        internal AgentReasoningGraph(IEnumerable<SessionData> sessions)
        {
            if (sessions == null) return;
            foreach (SessionData s in sessions)
            {
                if (s == null || (!s.Loaded && s.AgentLineage == null && s.ParentId == null && s.Kind == null &&
                    (s.AgentEvidence == null || s.AgentEvidence.Length == 0))) continue;
                string id = J.Id(s.Id);
                if (id == null) continue;
                Node node = Get(id);
                // A duplicate summary may corroborate an edge or expose a conflict. It is never
                // another member, nor do we add usage from multiple physical files of the same UUID.
                if (node.Session != null && node.Session != s) node.Duplicate = true;
                if (node.Session == null || Prefer(s, node.Session)) node.Session = s;
                AgentLineage meta = s.AgentLineage;
                node.Duplicate |= s.AmbiguousSource;
                string declaredRoot = RootOf(s);
                if (declaredRoot != null)
                {
                    node.Ambiguous |= node.DeclaredRoot != null && node.DeclaredRoot != declaredRoot;
                    node.DeclaredRoot = declaredRoot;
                }
                bool fromUser = meta != null && meta.UserThread;
                bool agent = s.Kind == "subagent";
                bool internalThread = s.Kind == "guardian" || (meta != null && meta.InternalThread);
                node.Internal |= internalThread;
                string parent = J.Id(s.ParentId);
                bool userFork = s.Kind == "root" && s.ForkedFrom != null && !agent;
                node.ClaimsRoot |= fromUser || userFork || (!agent && s.Kind == "root" && parent == null);
                node.Ambiguous |= (s.ParentId != null && (parent == null || parent == id)) ||
                    (meta != null && (meta.ParentConflict || meta.RootConflict));
                if (parent != null && !userFork && !internalThread && (!fromUser || agent))
                {
                    node.Claims.Add(parent); node.HeaderParent = true;
                }
                if (meta != null && meta.OtherParentId != null) node.Claims.Add(meta.OtherParentId);
            }
            // First establish which writers have a unique physical source. A competing file
            // cannot authorize opening a target file or introduce descendants via its receipts.
            foreach (Node node in new List<Node>(nodes.Values))
            {
                if (node.Duplicate || node.Ambiguous || node.Session == null) continue;
                foreach (AgentEvidencePoint e in node.Session.AgentEvidence ?? NoEvidence)
                {
                    if (e == null || (e.Kind != "created" && e.Kind != "parent") || J.Id(e.ParentId) != node.Id) continue;
                    string child = J.Id(e.ChildId);
                    if (child == null || child == node.Id) { node.Ambiguous = true; continue; }
                    Get(child).Claims.Add(node.Id);
                }
            }
            foreach (Node n in nodes.Values)
            {
                n.Ambiguous |= n.Claims.Count > 1 || n.Claims.Count > 0 && (n.ClaimsRoot || n.Internal);
                if (n.Ambiguous)
                {
                    foreach (string parent in n.Claims)
                    {
                        List<Node> list;
                        if (!disputed.TryGetValue(parent, out list)) disputed[parent] = list = new List<Node>();
                        list.Add(n);
                    }
                    continue;
                }
                if (n.Internal || n.Claims.Count == 0) continue;
                foreach (string parent in n.Claims) n.Parent = parent;
                Node p;
                if (nodes.TryGetValue(n.Parent, out p)) p.Children.Add(n);
            }
            foreach (Node n in nodes.Values)
                n.Children.Sort(delegate(Node a, Node b) { return String.CompareOrdinal(a.Id, b.Id); });
        }

        private Node Get(string id)
        {
            Node n;
            if (!nodes.TryGetValue(id, out n)) nodes[id] = n = new Node { Id = id };
            return n;
        }

        private static bool Prefer(SessionData a, SessionData b)
        {
            if (a.Loaded != b.Loaded) return a.Loaded;
            if (a.Partial != b.Partial) return !a.Partial;
            if (a.AttributionUncertain != b.AttributionUncertain) return !a.AttributionUncertain;
            if (a.Archived != b.Archived) return !a.Archived;
            return a.Requests > b.Requests;
        }

        internal Family Descendants(string selectedId)
        {
            const int limit = 1024;
            var result = new Family();
            Node selected;
            string id = J.Id(selectedId);
            if (id == null || !nodes.TryGetValue(id, out selected)) { result.Limited = true; return result; }
            var chain = new HashSet<string>(StringComparer.Ordinal);
            Node ancestor = selected;
            while (ancestor != null)
            {
                if (!chain.Add(ancestor.Id) || ancestor.Ambiguous)
                {
                    result.Branches.Add(new Branch { Node = selected });
                    result.Disputed++; result.Limited = true; return result;
                }
                if (ancestor.Parent == null) break;
                if (!nodes.TryGetValue(ancestor.Parent, out ancestor)) break;
            }
            string expectedRoot = RootOf(selected.Session);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<Branch>();
            queue.Enqueue(new Branch { Node = selected }); visited.Add(id);
            while (queue.Count > 0)
            {
                Branch branch = queue.Dequeue();
                Node owner = branch.Node;
                result.Branches.Add(branch);
                List<Node> conflicts;
                if (disputed.TryGetValue(owner.Id, out conflicts)) { result.Disputed += conflicts.Count; result.Limited = true; }
                result.Limited |= owner.Duplicate;
                foreach (Node child in owner.Children)
                {
                    string root = RootOf(child.Session);
                    if (!visited.Add(child.Id) || (root != null && expectedRoot != null && root != expectedRoot))
                    { result.Disputed++; result.Limited = true; continue; }
                    if (visited.Count > limit + 1) { result.Limited = true; break; }
                    queue.Enqueue(new Branch { Node = child, Depth = branch.Depth + 1 });
                }
            }
            return result;
        }

        internal static string RootOf(SessionData s)
        {
            if (s == null) return null;
            if (s.AgentLineage != null && s.AgentLineage.RootId != null) return s.AgentLineage.RootId;
            return s.Kind == "root" && s.ParentId == null ? J.Id(s.Id) : null;
        }
    }

    internal sealed partial class Reducer
    {
        internal int AgentGraphRevision { get { return agentEvidence.GraphRevision; } }
        internal SessionData AgentLinks()
        {
            return new SessionData { Id = data.Id, Kind = data.Kind, ParentId = data.ParentId,
                AgentLineage = data.AgentLineage, AgentEvidence = agentEvidence.Snapshot() };
        }
    }
}
