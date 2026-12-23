using System.Numerics;
using System.Runtime.CompilerServices;
using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace BotBrain.Maps;

/// <summary>
/// The route search over the navigation mesh (2026-12-22), in place of Detour's own.
/// <para>It finds the very routes DotRecast 2026.3.1's <c>FindPath</c> and sliced search find,
/// polygon for polygon: the same places for the polygons, the same costs, and the same order
/// of looking at them (least total first, the one met first on a tie), which
/// <c>RouteSearchTests</c> checks against the originals. What differs is the work: that
/// version sorts its whole list of open polygons again for nearly every polygon it takes
/// from it, and reaches everything through dictionaries and objects. Here the open polygons
/// are a heap and the mesh is flat arrays, worked out once for the map (<see cref="Graph"/>).</para>
/// </summary>
public sealed partial class NavMap
{
    /// <summary>What a search asks about the polygons, which are given by their index in the <see cref="Graph"/>. A struct, so that each kind gets a search compiled for it.</summary>
    private interface IRouteRule
    {
        bool Pass(int polygon);

        /// <summary>The cost from <paramref name="pa"/> to <paramref name="pb"/> across <paramref name="current"/>, come from <paramref name="previous"/> and going on into <paramref name="next"/> (either -1 for none).</summary>
        float Cost(RcVec3f pa, RcVec3f pb, int previous, int current, int next);
    }

    /// <summary>A walker's rule: <see cref="TraversalFilter"/>, or <see cref="OverlayFilter"/> with an overlay, and <see cref="TasteFilter"/> over it with a taste.</summary>
    private readonly struct WalkRule(Graph graph, byte[]? marks, NavTraversal traversal, int start, bool allowBreachable, float breachableCost, Func<Vector2, float>? taste) : IRouteRule
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Pass(int polygon)
        {
            if (marks is null)
                return traversal.Allows(graph.Area[polygon]);
            if (polygon == start)
                return true;
            byte mark = marks[polygon];
            return (mark == NavArea.Walkable || (mark == NavArea.Breachable && allowBreachable)) && traversal.Allows(graph.Area[polygon]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Cost(RcVec3f pa, RcVec3f pb, int previous, int current, int next)
        {
            float cost = RcVec3f.Distance(pa, pb) * traversal.Cost(graph.Area[current]);
            if (allowBreachable && next >= 0 && marks is not null && marks[next] == NavArea.Breachable)
                cost += breachableCost;
            // Never less than 1, or the search's estimate would overshoot.
            return taste is null ? cost : cost * MathF.Max(1f, taste(new Vector2((pa.X + pb.X) * 0.5f, (pa.Z + pb.Z) * 0.5f)));
        }
    }

    /// <summary>Any Detour filter as a rule, each polygon asked about once a search (a vehicle's looks at every barrier).</summary>
    private readonly struct FilterRule(Graph graph, IDtQueryFilter filter, byte[] asked) : IRouteRule
    {
        public bool Pass(int polygon)
        {
            byte known = asked[polygon];
            if (known == 0)
                asked[polygon] = known = filter.PassFilter(graph.Refs[polygon], graph.Tiles[polygon], graph.Polys[polygon]) ? (byte)1 : (byte)2;
            return known == 1;
        }

        public float Cost(RcVec3f pa, RcVec3f pb, int previous, int current, int next) => filter.GetCost(pa, pb,
            previous < 0 ? 0 : graph.Refs[previous], previous < 0 ? null! : graph.Tiles[previous], previous < 0 ? null! : graph.Polys[previous],
            graph.Refs[current], graph.Tiles[current], graph.Polys[current],
            next < 0 ? 0 : graph.Refs[next], next < 0 ? null! : graph.Tiles[next], next < 0 ? null! : graph.Polys[next]);
    }

    /// <summary>One thread's working memory for <see cref="Search"/>. Kept between searches; it grows to the largest so far.</summary>
    private sealed class RouteScratch
    {
        /// <summary>A polygon met by the search. Its number is the order it was first met in.</summary>
        public struct Node
        {
            public RcVec3f At;
            public float Cost, Total;
            public int Parent, Polygon;
            public bool Closed;
        }

        public Node[] Nodes = new Node[1024];
        /// <summary>The open ones, the least first (four children each): total cost in the high half, number in the low.</summary>
        public ulong[] Heap = new ulong[1024];
        public int HeapCount;
        /// <summary>For each of the graph's slots, the search that last met it and the number it got.</summary>
        public (int Search, int Node)[] Met = [];
        public int Search;

        private byte[] _asked = [];

        /// <summary>The overlay's marks by polygon index. Kept with the overlay, which never changes: two sides' searches take turns on a thread.</summary>
        public static byte[] MarksOf(Graph graph, NavOverlaySnapshot overlay)
        {
            if (overlay.RouteMarks is { } known && ReferenceEquals(known.Graph, graph))
                return known.Marks;
            byte[] marks = new byte[graph.Refs.Length];
            foreach ((long polygon, byte area) in overlay.PolyAreas)
                if (graph.Index.TryGetValue(polygon, out int i))
                    marks[i] = area;
            if (overlay.Out is { } outside)
                foreach (long polygon in outside.Polygons)
                    if (graph.Index.TryGetValue(polygon, out int i))
                        marks[i] = NavArea.Blocked;
            overlay.KeepMarks(graph, marks);
            return marks;
        }

        /// <summary>Room for one answer a polygon, none known yet.</summary>
        public byte[] Asked(Graph graph)
        {
            if (_asked.Length != graph.Refs.Length)
                _asked = new byte[graph.Refs.Length];
            else
                Array.Clear(_asked);
            return _asked;
        }

        /// <summary>Totals are never negative, and such floats sort as their bits do.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(float total, int node)
        {
            if (HeapCount == Heap.Length)
                Array.Resize(ref Heap, Heap.Length * 2);
            ulong[] heap = Heap;
            ulong key = ((ulong)BitConverter.SingleToUInt32Bits(total) << 32) | (uint)node;
            int i = HeapCount++;
            while (i > 0)
            {
                int up = (i - 1) >> 2;
                if (heap[up] <= key)
                    break;
                heap[i] = heap[up];
                i = up;
            }
            heap[i] = key;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public ulong Pop()
        {
            ulong[] heap = Heap;
            ulong least = heap[0];
            int count = --HeapCount;
            ulong key = heap[count];
            int i = 0;
            while (true)
            {
                int child = i * 4 + 1;
                if (child >= count)
                    break;
                int best = child, end = Math.Min(child + 4, count);
                ulong lowest = heap[child];
                for (int c = child + 1; c < end; c++)
                    if (heap[c] < lowest)
                        (lowest, best) = (heap[c], c);
                if (lowest >= key)
                    break;
                heap[i] = lowest;
                i = best;
            }
            heap[i] = key;
            return least;
        }
    }

    /// <summary>
    /// The polygons from <paramref name="start"/> to <paramref name="end"/> into <paramref name="path"/> (cut off
    /// where that is full); returns how many. When there is no way, or <paramref name="budget"/> polygons were looked
    /// at first, the last is not <paramref name="end"/> but the nearest to it that was met.
    /// </summary>
    /// <param name="sliced">As Detour's sliced search rather than its <c>FindPath</c>: one place for a polygon however
    /// it is come into, and none is reached again from a sibling.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Search<TRule>(Graph g, RouteScratch s, int start, int end, RcVec3f from, RcVec3f to, TRule rule, long[] path,
        bool sliced = false, int budget = int.MaxValue, CancellationToken ct = default) where TRule : struct, IRouteRule
    {
        const float scale = DtDefaultQueryHeuristic.H_SCALE;
        if (start == end)
        {
            path[0] = g.Refs[start];
            return 1;
        }
        if (s.Met.Length < g.Slots || s.Search == int.MaxValue)
        {
            s.Met = new (int, int)[g.Slots];
            s.Search = 0;
        }
        int search = ++s.Search, met = 1, looked = 0;
        (int Search, int Node)[] slots = s.Met;
        int[] outStart = g.OutStart, outTo = g.OutTo, outSlot = sliced ? g.OutTo : g.OutSlot;
        RcVec3f[] outAt = g.OutAt;
        RouteScratch.Node[] nodes = s.Nodes;
        s.HeapCount = 0;
        float total = RcVec3f.Distance(from, to) * scale;
        nodes[0] = new RouteScratch.Node { At = from, Total = total, Parent = -1, Polygon = start };
        slots[start] = (search, 0);
        s.Push(total, 0);
        int nearest = 0;
        float nearestLeft = total;
        while (s.HeapCount > 0)
        {
            ulong key = s.Pop();
            int current = (int)(uint)key;
            ref RouteScratch.Node taken = ref nodes[current];
            // A polygon met again by a cheaper way is in the heap once for each; only the cheapest counts.
            if (taken.Closed || BitConverter.SingleToUInt32Bits(taken.Total) != (uint)(key >> 32))
                continue;
            if (looked++ >= budget)
                break;
            if ((looked & 1023) == 0 && ct.IsCancellationRequested)
                return 0;
            taken.Closed = true;
            int polygon = taken.Polygon, parent = taken.Parent, cameFrom = parent < 0 ? -1 : nodes[parent].Polygon;
            if (polygon == end)
            {
                nearest = current;
                break;
            }
            RcVec3f here = taken.At;
            float soFar = taken.Cost;
            for (int k = outStart[polygon]; k < outStart[polygon + 1]; k++)
            {
                int next = outTo[k];
                if (next == cameFrom || !rule.Pass(next))
                    continue;
                ref (int Search, int Node) slot = ref slots[outSlot[k]];
                bool known = slot.Search == search;
                RcVec3f at;
                if (known)
                {
                    ref RouteScratch.Node there = ref nodes[slot.Node];
                    if (sliced && there.Parent >= 0 && there.Parent == parent)
                        continue;
                    at = there.At;
                }
                else
                {
                    at = outAt[k];
                }
                float cost = soFar + rule.Cost(here, at, cameFrom, polygon, next), left = 0;
                if (next == end)
                    cost += rule.Cost(at, to, polygon, next, -1);
                else
                    left = RcVec3f.Distance(at, to) * scale;
                total = cost + left;
                int number;
                if (known)
                {
                    number = slot.Node;
                    if (total >= nodes[number].Total)
                        continue;
                }
                else
                {
                    number = met++;
                    slot = (search, number);
                    if (number == nodes.Length)
                    {
                        Array.Resize(ref s.Nodes, nodes.Length * 2);
                        nodes = s.Nodes;
                    }
                }
                nodes[number] = new RouteScratch.Node { At = at, Cost = cost, Total = total, Parent = current, Polygon = next };
                s.Push(total, number);
                if (left < nearestLeft)
                    (nearestLeft, nearest) = (left, number);
            }
        }
        int length = 0;
        for (int n = nearest; n >= 0; n = nodes[n].Parent)
            length++;
        int place = length;
        for (int n = nearest; n >= 0; n = nodes[n].Parent)
            if (--place < path.Length)
                path[place] = g.Refs[nodes[n].Polygon];
        return Math.Min(length, path.Length);
    }

    /// <summary>A walker's way over the mesh into the thread's <c>Scratch.Path</c>; how many polygons, or 0 when there is no full way.</summary>
    private int SearchWalk(long start, long end, Vector3 from, Vector3 to, NavOverlaySnapshot? overlay, bool allowBreachable = false, float breachableCost = 200f,
        Func<Vector2, float>? taste = null)
    {
        Graph g = _graph.Value;
        if (!g.Index.TryGetValue(start, out int first) || !g.Index.TryGetValue(end, out int last))
            return 0;
        Scratch s = _scratch.Value!;
        WalkRule rule = overlay is { NeedsFilter: true }
            ? new WalkRule(g, RouteScratch.MarksOf(g, overlay), overlay.Traversal, first, allowBreachable, breachableCost, taste)
            : new WalkRule(g, null, NavTraversal.Default, first, false, 0, taste);
        int count = Search(g, s.Route, first, last, ToRecast(from), ToRecast(to), rule, s.Path);
        return count > 0 && s.Path[count - 1] == end ? count : 0;
    }

    /// <summary>The polygons of a way by any Detour filter, as Detour's sliced search finds it: at most <paramref name="budget"/> looked at, and the best part of the way when that is not enough. In this thread's <c>Scratch.Path</c>, until its next query.</summary>
    internal ReadOnlySpan<long> SearchPartWay(long start, long end, Vector3 from, Vector3 to, IDtQueryFilter filter, int budget, CancellationToken ct = default)
    {
        Graph g = _graph.Value;
        if (!g.Index.TryGetValue(start, out int first) || !g.Index.TryGetValue(end, out int last))
            return [];
        Scratch s = _scratch.Value!;
        return s.Path.AsSpan(0, Search(g, s.Route, first, last, ToRecast(from), ToRecast(to), new FilterRule(g, filter, s.Route.Asked(g)), s.Path, sliced: true, budget, ct));
    }

    /// <summary>Detour's own place for a polygon come into from another: the middle of the edge they share.</summary>
    private sealed class Portals(DtNavMesh mesh) : DtNavMeshQuery(mesh)
    {
        public bool Middle(long from, DtMeshTile fromTile, DtPoly fromPoly, long to, DtMeshTile toTile, DtPoly toPoly, out RcVec3f middle)
        {
            middle = default;
            return GetEdgeMidPoint(from, fromPoly, fromTile, to, toPoly, toTile, ref middle).Succeeded();
        }
    }
}
