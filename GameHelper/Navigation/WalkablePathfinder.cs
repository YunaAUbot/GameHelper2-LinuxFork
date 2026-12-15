namespace GameHelper.Navigation
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;
    using System.Threading;

    /// <summary>
    /// A* pathfinder that operates directly on the nibble-encoded walkability grid.
    /// Uses 8-directional movement with corner-cutting prevention,
    /// Euclidean distance heuristic, and a configurable iteration cap.
    /// </summary>
    public static class WalkablePathfinder
    {
        public enum Outcome { Found, BlockedStart, BlockedEnd, DistanceLimit, CostLimit, IterationLimit, Disconnected }
        public readonly record struct Result(List<Vector2>? Path, float Cost, Outcome Status)
        {
            public float SmoothedLength
            {
                get
                {
                    if (Path is not { Count: >= 2 }) return -1;
                    float length = 0;
                    for (int i = 1; i < Path.Count; i++) length += Vector2.Distance(Path[i - 1], Path[i]);
                    return length;
                }
            }
        }

        /// <summary>
        /// Maximum number of nodes the A* search will expand before giving up.
        /// Prevents runaway searches on disconnected or enormous maps.
        /// </summary>
        public const int DefaultMaxIterations = 1_000_000;

        /// <summary>
        /// Maximum straight-line (Euclidean) distance in grid cells between start and end.
        /// Paths beyond this distance are skipped without running A*.
        /// </summary>
        public const float DefaultMaxDistance = 2500f;

        // 8-directional neighbor offsets with movement costs.
        // Orthogonal moves cost 1.0, diagonal moves cost √2 ≈ 1.414.
        private static readonly (int dx, int dy, float cost)[] Neighbors =
        {
            ( 0, -1, 1.0f),
            ( 1, -1, 1.41421356f),
            ( 1,  0, 1.0f),
            ( 1,  1, 1.41421356f),
            ( 0,  1, 1.0f),
            (-1,  1, 1.41421356f),
            (-1,  0, 1.0f),
            (-1, -1, 1.41421356f),
        };

        /// <summary>
        /// Finds the shortest path from start to end on the walkability grid.
        /// Returns the path as a list of grid positions (start → end),
        /// or null if no path exists or start/end are blocked.
        /// </summary>
        /// <param name="walkableData">Nibble-encoded walkability byte array.</param>
        /// <param name="bytesPerRow">Number of bytes per logical row.</param>
        /// <param name="doorOverrides">Optional set of grid positions to force as walkable (open doors).</param>
        /// <param name="start">Start position in grid coordinates.</param>
        /// <param name="end">Goal position in grid coordinates.</param>
        /// <param name="maxIterations">Search budget (nodes to expand).</param>
        /// <param name="maxDistance">Maximum straight-line distance before skipping the search.</param>
        /// <param name="cancellationToken">Cancels search and smoothing after area changes.</param>
        /// <param name="maxCost">Maximum admissible A* path cost.</param>
        /// <param name="snapRadius">Maximum search radius for blocked endpoints.</param>
        /// <returns>Grid-space path from start to end, or null.</returns>
        public static List<Vector2>? FindPath(
            byte[] walkableData,
            int bytesPerRow,
            Vector2 start,
            Vector2 end,
            HashSet<(int, int)>? doorOverrides = null,
            int maxIterations = DefaultMaxIterations,
            float maxDistance = DefaultMaxDistance,
            CancellationToken cancellationToken = default,
            float maxCost = float.PositiveInfinity,
            int snapRadius = 300) =>
            Search(walkableData, bytesPerRow, start, end, doorOverrides, maxIterations, maxDistance,
                cancellationToken, maxCost, snapRadius).Path;

        // Charge diagnostics need the unbounded grid cost even when the displayed path
        // is too long. Share the search and omit predecessor storage in that case.
        public static Result Search(
            byte[] walkableData, int bytesPerRow, Vector2 start, Vector2 end,
            HashSet<(int, int)>? doorOverrides = null, int maxIterations = DefaultMaxIterations,
            float maxDistance = DefaultMaxDistance, CancellationToken cancellationToken = default,
            float maxCost = float.PositiveInfinity, int snapRadius = 300, bool measureBeyondLimit = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int startX = (int)Math.Round(start.X), startY = (int)Math.Round(start.Y);
            int endX = (int)Math.Round(end.X), endY = (int)Math.Round(end.Y);
            if (!TryFindNearestWalkable(walkableData, bytesPerRow, startX, startY, doorOverrides,
                    out startX, out startY, snapRadius, cancellationToken))
                return new(null, -1, Outcome.BlockedStart);

            double distanceX = (double)endX - startX, distanceY = (double)endY - startY;
            bool tooFar = maxDistance < 0 || distanceX * distanceX + distanceY * distanceY > (double)maxDistance * maxDistance;
            if (tooFar && !measureBeyondLimit) return new(null, -1, Outcome.DistanceLimit);
            if (!TryFindNearestWalkable(walkableData, bytesPerRow, endX, endY, doorOverrides,
                    out endX, out endY, snapRadius, cancellationToken))
                return new(null, -1, Outcome.BlockedEnd);
            if (startX == endX && startY == endY)
                return tooFar ? new(null, 0, Outcome.DistanceLimit) : new([new(startX, startY)], 0, Outcome.Found);

            var startKey = (startX, startY);
            var goalKey = (endX, endY);

            // A* data structures
            var openSet = new PriorityQueue<((int x, int y) node, float g), float>();
            var cameFrom = tooFar ? null : new Dictionary<(int x, int y), (int x, int y)>();
            var gScore = new Dictionary<(int x, int y), float>();

            float Heuristic(int x, int y)
            {
                var dx = endX - x;
                var dy = endY - y;
                return MathF.Sqrt(((float)dx * dx) + ((float)dy * dy));
            }

            gScore[startKey] = 0f;
            openSet.Enqueue((startKey, 0f), Heuristic(startX, startY));

            var iterations = 0;

            while (iterations < maxIterations && openSet.TryDequeue(out var entry, out var estimate))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (estimate > maxCost) return new(null, -1, Outcome.CostLimit);
                var current = entry.node;
                if (entry.g != gScore[current]) continue; // Superseded queue entry.
                iterations++;

                if (current == goalKey)
                {
                    if (cameFrom == null) return new(null, entry.g, Outcome.DistanceLimit);
                    var rawPath = ReconstructPath(cameFrom, current, startKey);
                    return new(SmoothPath(walkableData, bytesPerRow, rawPath, doorOverrides, cancellationToken),
                        entry.g, Outcome.Found);
                }

                var currentG = entry.g;

                // Expand neighbors
                foreach (var (dx, dy, moveCost) in Neighbors)
                {
                    var nx = current.x + dx;
                    var ny = current.y + dy;

                    if (!LineWalker.IsWalkable(walkableData, bytesPerRow, nx, ny, doorOverrides))
                    {
                        continue;
                    }

                    // Corner-cutting prevention:
                    // Diagonal moves are only allowed if both cardinal neighbors
                    // adjacent to the corner are also walkable.
                    // Example: moving to (x+1, y-1) requires (x+1, y) and (x, y-1) walkable.
                    if (dx != 0 && dy != 0)
                    {
                        if (!LineWalker.IsWalkable(walkableData, bytesPerRow, current.x + dx, current.y, doorOverrides) ||
                            !LineWalker.IsWalkable(walkableData, bytesPerRow, current.x, current.y + dy, doorOverrides))
                        {
                            continue;
                        }
                    }

                    var neighborKey = (nx, ny);
                    var tentativeG = currentG + moveCost;

                    if (!gScore.TryGetValue(neighborKey, out var existingG) ||
                        tentativeG < existingG)
                    {
                        if (cameFrom != null) cameFrom[neighborKey] = current;
                        gScore[neighborKey] = tentativeG;
                        var fScore = tentativeG + Heuristic(nx, ny);
                        openSet.Enqueue((neighborKey, tentativeG), fScore);
                    }
                }
            }

            return new(null, -1, openSet.Count == 0 ? Outcome.Disconnected : Outcome.IterationLimit);
        }

        /// <summary>
        /// Tries to find a walkable cell near (x,y) by scanning outward
        /// in expanding rings up to a limited radius.
        /// Uses an efficient perimeter-only scan — O(r) per ring.
        /// </summary>
        private static bool TryFindNearestWalkable(
            byte[] walkableData,
            int bytesPerRow,
            int x,
            int y,
            HashSet<(int, int)>? doorOverrides,
            out int resultX,
            out int resultY,
            int maxRadius, CancellationToken cancellationToken)
        {
            // Check the target cell itself first
            if (LineWalker.IsWalkable(walkableData, bytesPerRow, x, y, doorOverrides))
            {
                resultX = x;
                resultY = y;
                return true;
            }

            // Expanding ring search — only walk the perimeter of each ring
            for (var r = 1; r <= maxRadius; r++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Top and bottom edges (including corners)
                for (var dx = -r; dx <= r; dx++)
                {
                    if (LineWalker.IsWalkable(walkableData, bytesPerRow, x + dx, y - r, doorOverrides))
                    {
                        resultX = x + dx;
                        resultY = y - r;
                        return true;
                    }

                    if (LineWalker.IsWalkable(walkableData, bytesPerRow, x + dx, y + r, doorOverrides))
                    {
                        resultX = x + dx;
                        resultY = y + r;
                        return true;
                    }
                }

                // Left and right edges (excluding corners already checked above)
                for (var dy = -r + 1; dy <= r - 1; dy++)
                {
                    if (LineWalker.IsWalkable(walkableData, bytesPerRow, x - r, y + dy, doorOverrides))
                    {
                        resultX = x - r;
                        resultY = y + dy;
                        return true;
                    }

                    if (LineWalker.IsWalkable(walkableData, bytesPerRow, x + r, y + dy, doorOverrides))
                    {
                        resultX = x + r;
                        resultY = y + dy;
                        return true;
                    }
                }
            }

            resultX = 0;
            resultY = 0;
            return false;
        }

        /// <summary>
        /// Walks the cameFrom map backwards from goal to start,
        /// producing a forward-ordered list of grid positions.
        /// </summary>
        private static List<Vector2> ReconstructPath(
            Dictionary<(int x, int y), (int x, int y)> cameFrom,
            (int x, int y) current,
            (int x, int y) start)
        {
            var path = new List<Vector2> { new(current.x, current.y) };

            while (current != start)
            {
                current = cameFrom[current];
                path.Add(new Vector2(current.x, current.y));
            }

            path.Reverse();
            return path;
        }

        /// <summary>
        /// Simplifies a grid path by greedily removing intermediate points
        /// that are visible from earlier points (line-of-sight unwalkable check).
        /// Collapses long straight segments to just their endpoints,
        /// dramatically reducing the number of rendered line segments.
        /// </summary>
        internal static List<Vector2> SmoothPath(
            byte[] walkableData,
            int bytesPerRow,
            List<Vector2> rawPath,
            HashSet<(int, int)>? doorOverrides = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rawPath.Count <= 2)
            {
                return rawPath;
            }

            var result = new List<Vector2> { rawPath[0] };
            var currentIdx = 0;

            while (currentIdx < rawPath.Count - 1)
            {
                // Try to connect to the farthest visible point ahead
                var farthest = currentIdx + 1;
                for (var i = rawPath.Count - 1; i > currentIdx; i--)
                {
                    var isClear = LineWalker.IsLineClear(
                        walkableData, bytesPerRow,
                        rawPath[currentIdx], rawPath[i],
                        doorOverrides, cancellationToken);

                    if (isClear)
                    {
                        farthest = i;
                        break;
                    }
                }

                currentIdx = farthest;
                result.Add(rawPath[currentIdx]);
            }

            return result;
        }
    }
}
