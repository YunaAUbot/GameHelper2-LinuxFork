namespace Atlas2
{
    using System.Collections.Generic;
    using Grid = GameOffsets.Natives.StdTuple2D<int>;

    // Both overlays draw different targets over the same frontier. Keep screen coordinates out
    // of this cache; the tree is independent of pan, zoom, labels and reward prices.
    internal sealed class AtlasRouteCache
    {
        private readonly HashSet<Grid> sources = new();
        private readonly HashSet<Grid> blocked = new();
        private readonly HashSet<Grid> terminal = new();
        private readonly Dictionary<Grid, (Grid Parent, int Hops)> tree = new();
        private readonly Dictionary<Grid, List<Grid>> paths = new();
        private readonly Queue<Grid> queue = new();
        private bool built;
        private int cachedSteps;
        private long builds;

        internal IReadOnlyDictionary<Grid, IReadOnlyList<Grid>> Graph { get; private set; }
        internal int AccessibleCount => sources.Count;
        internal bool IsSource(Grid grid) => sources.Contains(grid);

        internal object GetDiagnostics() => new
        {
            Accessible = sources.Count,
            Blocked = blocked.Count,
            TargetOnly = terminal.Count,
            Reachable = built ? tree.Count : (int?)null,
            TreeBuilds = builds,
            CachedPaths = paths.Count,
        };

        internal void Reset(IReadOnlyDictionary<Grid, IReadOnlyList<Grid>> graph)
        {
            Graph = graph;
            sources.Clear();
            blocked.Clear();
            terminal.Clear();
            tree.Clear();
            paths.Clear();
            cachedSteps = 0;
            built = false;
        }

        internal void AddNode(Grid grid, bool accessible, bool failed = false, bool targetOnly = false)
        {
            if (failed || targetOnly)
            {
                (failed ? blocked : terminal).Add(grid);
                sources.Remove(grid);
            }
            else if (accessible && !blocked.Contains(grid) && !terminal.Contains(grid))
            {
                sources.Add(grid);
            }
        }

        // A single multi-source BFS covers all targets, including hideouts. Failed nodes are
        // impassable; a target-only map may be reached but cannot start or extend a route.
        private void EnsureTree()
        {
            if (built) return;
            foreach (var source in sources)
            {
                tree.Add(source, (source, 0));
                queue.Enqueue(source);
            }

            while (queue.TryDequeue(out var current))
            {
                if (!Graph.TryGetValue(current, out var neighbors)) continue;
                int hops = tree[current].Hops + 1;
                for (int i = 0; i < neighbors.Count; i++)
                {
                    var next = neighbors[i];
                    if (!blocked.Contains(next) && tree.TryAdd(next, (current, hops)) && !terminal.Contains(next))
                        queue.Enqueue(next);
                }
            }

            built = true;
            builds++;
        }

        internal int DistanceTo(Grid target)
        {
            EnsureTree();
            return tree.TryGetValue(target, out var step) ? step.Hops : -1;
        }

        internal List<Grid> PathTo(Grid target, int maxHops = int.MaxValue)
        {
            int hops = DistanceTo(target);
            if (hops < 0 || hops > maxHops) return null;
            if (paths.TryGetValue(target, out var cached)) return cached;

            var path = new List<Grid>(hops + 1) { target };
            var current = target;
            for (int i = 0; i < hops; i++)
            {
                current = tree[current].Parent;
                path.Add(current);
            }
            path.Reverse();

            // Broad searches over a long chain must not retain quadratic path storage.
            if (cachedSteps + path.Count <= tree.Count * 8)
            {
                paths.Add(target, path);
                cachedSteps += path.Count;
            }
            return path;
        }
    }
}
