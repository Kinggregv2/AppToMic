// Tidy layout: arranges nodes in columns from left to right along the wires, without overlaps.
// Same file on Windows (Tidy.cs in the repo root): keep it C# 5.
using System;
using System.Collections.Generic;
using System.Linq;

namespace AppToMic
{
    static class Tidy
    {
        const float GapX = 90, GapY = 40, GroupGap = 80;

        // Moves the given nodes (the rest stay put and are kept clear of).
        // Returns the old positions so the tidy can be undone.
        public static Dictionary<Node, float[]> Arrange(Graph g, List<Node> which, float nodeW, Func<Node, float> heightOf)
        {
            var old = new Dictionary<Node, float[]>();
            if (which.Count == 0) return old;
            List<Link> links; List<Node> all;
            lock (g.Lock) { links = g.Links.ToList(); all = g.Nodes.ToList(); }
            var set = new HashSet<Node>(which);
            foreach (var n in which) old[n] = new float[] { n.X, n.Y };
            float left = which.Min(n => n.X), top = which.Min(n => n.Y);

            var outs = new Dictionary<Node, List<Node>>(); var ins = new Dictionary<Node, List<Node>>();
            foreach (var n in which) { outs[n] = new List<Node>(); ins[n] = new List<Node>(); }
            foreach (var l in links)
                if (l.From != l.To && set.Contains(l.From) && set.Contains(l.To) && !outs[l.From].Contains(l.To))
                { outs[l.From].Add(l.To); ins[l.To].Add(l.From); }

            // groups of connected nodes, biggest first; lone nodes go in a grid at the end
            var seen = new HashSet<Node>(); var groups = new List<List<Node>>(); var lone = new List<Node>();
            foreach (var start in which.OrderBy(n => n.Y).ThenBy(n => n.X))
            {
                if (seen.Contains(start)) continue;
                var grp = new List<Node>(); var stack = new Stack<Node>(); stack.Push(start); seen.Add(start);
                while (stack.Count > 0)
                {
                    var n = stack.Pop(); grp.Add(n);
                    foreach (var m in outs[n].Concat(ins[n])) if (seen.Add(m)) stack.Push(m);
                }
                if (grp.Count == 1) lone.Add(start); else groups.Add(grp);
            }

            float y0 = top;
            foreach (var grp in groups)
            {
                float bottom = Place(grp, outs, ins, left, y0, nodeW, heightOf);
                y0 = bottom + GroupGap;
            }
            if (lone.Count > 0)
            {
                int perRow = Math.Max(1, Math.Min(6, (int)Math.Ceiling(Math.Sqrt(lone.Count))));
                float x = left, rowH = 0; int c = 0;
                foreach (var n in lone)
                {
                    if (c == perRow) { c = 0; x = left; y0 += rowH + GapY; rowH = 0; }
                    n.X = x; n.Y = y0; rowH = Math.Max(rowH, heightOf(n)); x += nodeW + GapX; c++;
                }
            }

            // keep clear of the nodes that weren't tidied: move the whole block down until nothing overlaps
            var others = all.Where(n => !set.Contains(n)).ToList();
            for (int guard = 0; guard < 1000 && others.Count > 0; guard++)
            {
                float push = 0;
                foreach (var a in which) foreach (var b in others)
                    if (a.X < b.X + nodeW + 20 && b.X < a.X + nodeW + 20 && a.Y < b.Y + heightOf(b) + GapY && b.Y < a.Y + heightOf(a) + GapY)
                        push = Math.Max(push, b.Y + heightOf(b) + GapY - a.Y);
                if (push <= 0) break;
                foreach (var a in which) a.Y += push;
            }
            return old;
        }

        // One connected group: columns by wire depth, rows ordered to cross as few wires as possible.
        static float Place(List<Node> grp, Dictionary<Node, List<Node>> outs, Dictionary<Node, List<Node>> ins, float left, float top, float nodeW, Func<Node, float> heightOf)
        {
            // drop wires that loop back (feedback) so the depth is defined
            var fwd = new Dictionary<Node, List<Node>>(); var back = new Dictionary<Node, List<Node>>();
            foreach (var n in grp) { fwd[n] = new List<Node>(); back[n] = new List<Node>(); }
            var state = new Dictionary<Node, int>();
            foreach (var root in grp.OrderBy(n => ins[n].Count).ThenBy(n => n.X))
            {
                if (state.ContainsKey(root)) continue;
                var stack = new Stack<KeyValuePair<Node, int>>();
                stack.Push(new KeyValuePair<Node, int>(root, 0)); state[root] = 1;
                while (stack.Count > 0)
                {
                    var top2 = stack.Pop(); var n = top2.Key; int i = top2.Value;
                    if (i < outs[n].Count)
                    {
                        stack.Push(new KeyValuePair<Node, int>(n, i + 1));
                        var m = outs[n][i]; int st;
                        if (!state.TryGetValue(m, out st)) { fwd[n].Add(m); back[m].Add(n); state[m] = 1; stack.Push(new KeyValuePair<Node, int>(m, 0)); }
                        else if (st == 2) { fwd[n].Add(m); back[m].Add(n); }
                    }
                    else state[n] = 2;
                }
            }

            // column = longest path from a node with no inputs
            var layer = new Dictionary<Node, int>();
            var order = TopoOrder(grp, fwd, back);
            foreach (var n in order) layer[n] = back[n].Count == 0 ? 0 : back[n].Max(p => layer[p] + 1);
            // pull sources right, next to what they feed
            foreach (var n in order.AsEnumerable().Reverse())
                if (back[n].Count == 0 && fwd[n].Count > 0) layer[n] = fwd[n].Min(m => layer[m]) - 1;
            int cols = layer.Values.Max() + 1;
            var col = new List<List<Node>>();
            for (int c = 0; c < cols; c++) col.Add(grp.Where(n => layer[n] == c).OrderBy(n => n.Y).ToList());

            // order rows: a few sweeps by the average row of the neighbours
            for (int pass = 0; pass < 6; pass++)
            {
                bool down = pass % 2 == 0;
                for (int k = 1; k < cols; k++)
                {
                    int c = down ? k : cols - 1 - k, refc = down ? c - 1 : c + 1;
                    var pos = new Dictionary<Node, int>();
                    for (int i = 0; i < col[refc].Count; i++) pos[col[refc][i]] = i;
                    var cur = col[c];
                    var key = new Dictionary<Node, double>();
                    for (int i = 0; i < cur.Count; i++)
                    {
                        var nb = (down ? back[cur[i]] : fwd[cur[i]]).Where(pos.ContainsKey).ToList();
                        key[cur[i]] = nb.Count > 0 ? nb.Average(m => pos[m]) : i;
                    }
                    col[c] = cur.OrderBy(n => key[n]).ToList();
                }
            }

            // place: each node level with the middle of its inputs where there's room
            float bottom = top;
            for (int c = 0; c < cols; c++)
            {
                float x = left + c * (nodeW + GapX), next = top;
                foreach (var n in col[c])
                {
                    var ps = back[n].Where(p => layer[p] < c).ToList();
                    float want = ps.Count > 0 ? ps.Average(p => p.Y) : next;
                    n.X = x; n.Y = Math.Max(next, want);
                    next = n.Y + heightOf(n) + GapY;
                }
                bottom = Math.Max(bottom, next - GapY);
            }
            return bottom;
        }

        static List<Node> TopoOrder(List<Node> grp, Dictionary<Node, List<Node>> fwd, Dictionary<Node, List<Node>> back)
        {
            var need = grp.ToDictionary(n => n, n => back[n].Count);
            var q = new Queue<Node>(grp.Where(n => need[n] == 0).OrderBy(n => n.Y));
            var res = new List<Node>();
            while (q.Count > 0)
            {
                var n = q.Dequeue(); res.Add(n);
                foreach (var m in fwd[n]) if (--need[m] == 0) q.Enqueue(m);
            }
            return res;
        }
    }
}
