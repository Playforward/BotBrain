using System.Numerics;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;

namespace BotBrain.Maps;

/// <summary>
/// A level's navigation mesh (Recast/Detour through DotRecast, zlib
/// licence): every floor a body can walk, upstairs and indoors included,
/// as polygons, with one-way links where a body can drop off a ledge.
/// Built offline by the map tool (BotBrain.MapTool, NavMeshBuild.cs) and
/// carried in the map package from version 3.
/// <para>Positions here are the brain's: x and y on the ground, z up.
/// Recast's own are y-up; the swap is made at this class's edge and
/// nowhere else.</para>
/// </summary>
public sealed partial class NavMap
{
    /// <summary>The body the mesh was built for: its radius and height, the step it can climb, the drop it will take, the cell size. Written into the package.</summary>
    public sealed record Body(float Radius, float Height, float Climb, float MaxDrop, float CellSize);

    /// <summary>Detour's query object and buffers, one set per thread (two matches on one level share this map).</summary>
    private sealed class Scratch(DtNavMesh mesh)
    {
        public readonly DtNavMeshQuery Query = new(mesh);
        public readonly long[] Path = new long[4096];
        public readonly DtStraightPath[] Straight = new DtStraightPath[1024];
        public readonly long[] Visited = new long[32];
        public readonly long[] Near = new long[256];
        public readonly long[] AreaQuery = new long[1024];
        public readonly RouteScratch Route = new();
    }

    private readonly ThreadLocal<Scratch> _scratch;
    /// <summary>The map's own filter: polygons in use, weighed by <see cref="NavTraversal.Default"/>'s area costs.</summary>
    private readonly TraversalFilter _filter = new(NavTraversal.Default);

    /// <summary>
    /// Passes polygons with any flag (in use) whose area <paramref name="traversal"/>
    /// allows, at their length times their area's cost (as Detour's default filter,
    /// with the traversal's costs).
    /// </summary>
    private sealed class TraversalFilter(NavTraversal traversal) : IDtQueryFilter
    {
        public bool PassFilter(long polyRef, DtMeshTile tile, DtPoly poly) => poly.flags != 0 && traversal.Allows(poly.GetArea());

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly,
            long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly) =>
            RcVec3f.Distance(pa, pb) * traversal.Cost(curPoly.GetArea());
    }

    /// <summary>The filter for a query under <paramref name="overlay"/>: the map's own when the overlay neither blocks nor re-weighs anything.</summary>
    private IDtQueryFilter FilterFor(NavOverlaySnapshot? overlay, long allowStartPoly = 0, bool allowBreachable = false, float breachableCost = 200f) =>
        overlay is { NeedsFilter: true } ? new OverlayFilter(overlay, allowStartPoly, allowBreachable, breachableCost) : _filter;
    private DtNavMeshQuery _query => _scratch.Value!.Query;
    private long[] _path => _scratch.Value!.Path;
    private DtStraightPath[] _straight => _scratch.Value!.Straight;

    public DtNavMesh Mesh { get; }
    public Body BuiltFor { get; }

    public NavMap(DtNavMesh mesh, Body builtFor)
    {
        Mesh = mesh;
        BuiltFor = builtFor;
        _scratch = new ThreadLocal<Scratch>(() => new Scratch(mesh));
        _graph = NewGraph();
    }

    private Lazy<Graph> NewGraph() => new(() => new Graph(this), LazyThreadSafetyMode.ExecutionAndPublication);

    public static RcVec3f ToRecast(Vector3 p) => new(p.X, p.Z, p.Y);
    public static Vector3 FromRecast(RcVec3f p) => new(p.X, p.Z, p.Y);

    /// <summary>
    /// Switches off every polygon that cannot be walked to from any of
    /// <paramref name="starts"/> (roofs, closed rooms, the hills outside the
    /// play area), so nothing routes onto them. Returns how many stay on.
    /// <paramref name="never"/>: polygons left off, and not walked through, whatever leads to them (<see cref="BuriedFloor"/>).
    /// </summary>
    public int KeepReachable(IEnumerable<Vector3> starts, IReadOnlySet<long>? never = null)
    {
        HashSet<long> reached = Reach(starts, never);
        int kept = 0;
        for (int t = 0; t < Mesh.GetMaxTiles(); t++)
        {
            DtMeshTile? tile = Mesh.GetTile(t);
            if (tile?.data?.header is not { } header)
                continue;
            long baseRef = Mesh.GetPolyRefBase(tile);
            for (int p = 0; p < header.polyCount; p++)
            {
                bool on = reached.Contains(baseRef | (long)p);
                tile.data.polys[p].flags = on ? Walkable : 0;
                kept += on && tile.data.polys[p].GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION ? 1 : 0;
            }
        }
        _graph = NewGraph();
        return kept;
    }

    /// <summary>
    /// Switches off every polygon whose middle lies outside all of the play areas
    /// (polygons in x, y): the level's out of bounds. Returns how many it switched off.
    /// </summary>
    public int KeepWithin(IReadOnlyList<Vector2[]> areas)
    {
        int off = 0;
        for (int t = 0; t < Mesh.GetMaxTiles(); t++)
        {
            DtMeshTile? tile = Mesh.GetTile(t);
            if (tile?.data?.header is not { } header)
                continue;
            for (int p = 0; p < header.polyCount; p++)
            {
                DtPoly poly = tile.data.polys[p];
                if (poly.flags == 0 || poly.vertCount == 0)
                    continue;
                Vector2 centre = default;
                for (int k = 0; k < poly.vertCount; k++)
                    centre += new Vector2(tile.data.verts[poly.verts[k] * 3], tile.data.verts[poly.verts[k] * 3 + 2]) / poly.vertCount;
                if (!MeshMapOptions.InsideAny(areas, centre))
                {
                    poly.flags = 0;
                    off++;
                }
            }
        }
        _graph = NewGraph();
        return off;
    }

    /// <summary>Every polygon a walk (drop links included) reaches from the floors under <paramref name="starts"/>.</summary>
    private HashSet<long> Reach(IEnumerable<Vector3> starts, IReadOnlySet<long>? never = null)
    {
        HashSet<long> reached = [];
        Stack<long> open = new();
        foreach (Vector3 start in starts)
        {
            // The floor under that point (1.5 m down at most), not merely the nearest: a spawn on a
            // platform must not start from the ground under it.
            if (Floor(start, out long polygon, out _, across: 3f, below: 1.5f, above: 1f) && never?.Contains(polygon) != true && reached.Add(polygon))
                open.Push(polygon);
        }
        Flood(reached, open, never);
        return reached;
    }

    /// <summary>Adds to <paramref name="reached"/> everything the polygons in <paramref name="open"/> lead to.</summary>
    private void Flood(HashSet<long> reached, Stack<long> open, IReadOnlySet<long>? never = null)
    {
        while (open.Count > 0)
        {
            long current = open.Pop();
            Mesh.GetTileAndPolyByRefUnsafe(current, out DtMeshTile tile, out DtPoly poly);
            for (int link = poly.firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
            {
                long next = tile.links[link].refs;
                if (next != 0 && never?.Contains(next) != true && reached.Add(next))
                    open.Push(next);
            }
        }
    }

    /// <summary>A query filter that passes only the polygons in a set.</summary>
    private sealed class Only(HashSet<long> refs) : IDtQueryFilter
    {
        public bool PassFilter(long polyRef, DtMeshTile tile, DtPoly poly) => refs.Contains(polyRef);

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly) =>
            RcVec3f.Distance(pa, pb);
    }

    /// <summary>
    /// Floors a body is put on that no walk from <paramref name="starts"/>' floors joins
    /// up with: for each of <paramref name="landings"/> (where a body comes down from a
    /// spawn point high in the air), if nothing walkable from its floor leads to the
    /// floor the starts reach, the shortest way off: a one-way link from the edge of
    /// that floor across at most <paramref name="maxGap"/> metres onto floor the starts
    /// reach, no higher than a step and no lower than a drop, with the way across
    /// <paramref name="clear"/> at knee, waist and chest height. A landing whose floor
    /// has no such edge gets none (reported by the map tool). Ask this of a mesh
    /// fresh from the build, before <see cref="KeepReachable"/> switches anything off;
    /// then build again with the links and keep the landings' floors along with the starts'.
    /// </summary>
    public List<(Vector3 From, Vector3 To)> WaysOff(IEnumerable<Vector3> starts, IEnumerable<Vector3> landings, Func<Vector3, Vector3, bool> clear, float maxGap = 2.5f)
    {
        HashSet<long> reached = Reach(starts);
        Only onReached = new(reached);
        HashSet<long> seen = [];
        List<(Vector3 From, Vector3 To)> ways = [];
        float[] heights = [0.5f, 1.0f, 1.5f];
        foreach (Vector3 landing in landings)
        {
            if (!Floor(landing, out long first, out _, across: 1.5f, below: 1.5f, above: 1f) || reached.Contains(first) || !seen.Add(first))
                continue;
            // The floor it lands on, and everything a walk from there reaches.
            HashSet<long> pocket = [first];
            Flood(pocket, new Stack<long>([first]));
            seen.UnionWith(pocket);
            if (pocket.Overlaps(reached))
                continue; // it walks off by itself (only the floor under it needs keeping)

            float bestGap = float.MaxValue;
            (Vector3 From, Vector3 To) best = default;
            foreach (long polyRef in pocket)
            {
                Mesh.GetTileAndPolyByRefUnsafe(polyRef, out DtMeshTile tile, out DtPoly poly);
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND)
                    continue;
                Vector3 Vert(int k) => FromRecast(new RcVec3f(tile.data.verts[poly.verts[k] * 3], tile.data.verts[poly.verts[k] * 3 + 1], tile.data.verts[poly.verts[k] * 3 + 2]));
                Vector3 centre = default;
                for (int k = 0; k < poly.vertCount; k++)
                    centre += Vert(k) / poly.vertCount;
                for (int k = 0; k < poly.vertCount; k++)
                {
                    // An edge with a link into the pocket is inside it; every other edge is a way out to look over.
                    bool inside = false;
                    for (int link = poly.firstLink; link != DtDetour.DT_NULL_LINK && !inside; link = tile.links[link].next)
                        inside = tile.links[link].edge == k && pocket.Contains(tile.links[link].refs);
                    if (inside)
                        continue;
                    Vector3 a = Vert(k), b = Vert((k + 1) % poly.vertCount);
                    Vector2 along = new(b.X - a.X, b.Y - a.Y);
                    float length = along.Length();
                    if (length < 0.3f)
                        continue;
                    along /= length;
                    Vector2 outward = new(along.Y, -along.X);
                    Vector2 mid = new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                    if (Vector2.Dot(outward, mid - new Vector2(centre.X, centre.Y)) < 0)
                        outward = -outward;
                    for (float s = Math.Min(0.25f, length / 2); s <= length - 0.1f; s += 0.5f)
                    {
                        Vector3 edge = Vector3.Lerp(a, b, s / length) - new Vector3(outward * 0.05f, 0);
                        for (float gap = 0.3f; gap <= maxGap && gap < bestGap; gap += 0.3f)
                        {
                            Vector2 out2 = new Vector2(edge.X, edge.Y) + outward * gap;
                            float low = edge.Z - BuiltFor.MaxDrop, high = edge.Z + BuiltFor.Climb;
                            _query.FindNearestPoly(ToRecast(new Vector3(out2, (low + high) / 2)), new RcVec3f(0.2f, (high - low) / 2, 0.2f), onReached,
                                out long landRef, out RcVec3f landR, out bool over);
                            if (landRef == 0 || !over)
                                continue;
                            Vector3 land = FromRecast(landR);
                            if (land.Z < low - 1e-3f || land.Z > high + 1e-3f)
                                continue;
                            float top = MathF.Max(edge.Z, land.Z);
                            bool open = true;
                            foreach (float h in heights)
                                open &= clear(new Vector3(edge.X, edge.Y, top + h), new Vector3(out2, top + h));
                            open &= land.Z >= edge.Z || clear(new Vector3(out2, edge.Z + 0.5f), new Vector3(out2, land.Z + 0.3f));
                            if (!open)
                                break; // something in the way out there: no further try from this spot
                            bestGap = gap;
                            best = (edge, land);
                            break;
                        }
                    }
                }
            }
            if (bestGap < float.MaxValue)
                ways.Add(best);
        }
        return ways;
    }

    /// <summary>The flag every polygon a body can reach carries; unreachable ones carry none and no query uses them.</summary>
    public const int Walkable = 1;

    /// <summary>Whether a polygon is in use (reachable from a spawn).</summary>
    public static bool InUse(DtPoly poly) => (poly.flags & Walkable) != 0;

    /// <summary>Tiles holding polygons, polygons in all, and one-way drop links.</summary>
    public (int Tiles, int Polygons, int Links) Count()
    {
        int tiles = 0, polygons = 0, links = 0;
        for (int i = 0; i < Mesh.GetMaxTiles(); i++)
        {
            if (Mesh.GetTile(i)?.data?.header is not { } header)
                continue;
            tiles++;
            polygons += header.polyCount - header.offMeshConCount;
            links += header.offMeshConCount;
        }
        return (tiles, polygons, links);
    }

    /// <summary>[guess] How much further a floor beside a point counts than one under it.</summary>
    private const float BesideFloorM = 0.25f;

    /// <summary>Per-world runtime query filter applying a <see cref="NavOverlaySnapshot"/> without mutating the shared mesh.</summary>
    private sealed class OverlayFilter(NavOverlaySnapshot overlay, long allowStartPoly = 0, bool allowBreachable = false, float breachableCost = 200f) : IDtQueryFilter
    {
        public bool PassFilter(long polyRef, DtMeshTile tile, DtPoly poly)
        {
            if ((poly.flags & Walkable) == 0)
                return false;
            if (polyRef == allowStartPoly)
                return true;
            return overlay.Traversal.Allows(poly.GetArea()) && !overlay.IsPolyBlocked(polyRef, allowBreachable);
        }

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly,
            long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
        {
            float cost = RcVec3f.Distance(pa, pb) * overlay.Traversal.Cost(curPoly.GetArea());
            if (allowBreachable && nextRef != 0 && overlay.PolyArea(nextRef) == NavArea.Breachable)
                cost += breachableCost;
            return cost;
        }
    }

    /// <summary>Returns every walkable polygon intersecting the given oriented bounding box (in brain coordinates).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public long[] PolygonsInObb(Vector3 center, Vector3 halfExtents, float yaw)
    {
        float cos = MathF.Cos(yaw), sin = MathF.Sin(yaw);
        float pad = BuiltFor.Radius;
        float hx = halfExtents.X + pad, hy = halfExtents.Y + pad;
        float ex = hx * MathF.Abs(cos) + hy * MathF.Abs(sin);
        float ey = hx * MathF.Abs(sin) + hy * MathF.Abs(cos);
        float ez = halfExtents.Z + 0.5f;
        Scratch s = _scratch.Value!;
        s.Query.QueryPolygons(ToRecast(center), new RcVec3f(ex, ez, ey), _filter, s.AreaQuery, out int count, s.AreaQuery.Length);
        if (count == 0)
            return [];
        BlockedVolume box = BlockedVolume.Box(center, halfExtents, yaw, null);
        List<long> hits = [];
        for (int i = 0; i < count; i++)
        {
            long r = s.AreaQuery[i];
            if (!Mesh.GetTileAndPolyByRef(r, out DtMeshTile tile, out DtPoly poly).Succeeded())
                continue;
            if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
            {
                Vector3 a = FromRecast(new RcVec3f(tile.data.verts[poly.verts[0] * 3], tile.data.verts[poly.verts[0] * 3 + 1], tile.data.verts[poly.verts[0] * 3 + 2]));
                Vector3 b = FromRecast(new RcVec3f(tile.data.verts[poly.verts[1] * 3], tile.data.verts[poly.verts[1] * 3 + 1], tile.data.verts[poly.verts[1] * 3 + 2]));
                if (box.IntersectsSegment(a, b, pad))
                    hits.Add(r);
            }
            else if (box.OverlapsPolygon(tile, poly, pad))
            {
                hits.Add(r);
            }
        }
        return [.. hits];
    }

    /// <summary>Returns every walkable polygon intersecting the given upright cylinder (in brain coordinates).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public long[] PolygonsInCylinder(Vector3 center, float radiusM, float heightM)
    {
        float pad = BuiltFor.Radius;
        float r = radiusM + pad;
        float halfZ = heightM * 0.5f + 0.5f;
        Vector3 mid = new(center.X, center.Y, center.Z + heightM * 0.5f);
        Scratch s = _scratch.Value!;
        s.Query.QueryPolygons(ToRecast(mid), new RcVec3f(r, halfZ, r), _filter, s.AreaQuery, out int count, s.AreaQuery.Length);
        if (count == 0)
            return [];
        BlockedVolume cyl = BlockedVolume.Cylinder(center, radiusM, heightM);
        List<long> hits = [];
        for (int i = 0; i < count; i++)
        {
            long polyRef = s.AreaQuery[i];
            if (!Mesh.GetTileAndPolyByRef(polyRef, out DtMeshTile tile, out DtPoly poly).Succeeded())
                continue;
            if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
            {
                Vector3 a = FromRecast(new RcVec3f(tile.data.verts[poly.verts[0] * 3], tile.data.verts[poly.verts[0] * 3 + 1], tile.data.verts[poly.verts[0] * 3 + 2]));
                Vector3 b = FromRecast(new RcVec3f(tile.data.verts[poly.verts[1] * 3], tile.data.verts[poly.verts[1] * 3 + 1], tile.data.verts[poly.verts[1] * 3 + 2]));
                if (cyl.IntersectsSegment(a, b, pad))
                    hits.Add(polyRef);
            }
            else if (cyl.OverlapsPolygon(tile, poly, pad))
            {
                hits.Add(polyRef);
            }
        }
        return [.. hits];
    }

    /// <summary>
    /// The walkable floor under (or nearest) a point: within <paramref name="across"/>
    /// metres sideways and from <paramref name="below"/> under it to <paramref name="above"/> over it.
    /// </summary>
    /// <remarks>
    /// The nearest by the floor's own height under the point, not Detour's
    /// FindNearestPoly: that measures from the middle of the box and counts
    /// every floor within a step of it as equally near, keeping whichever it
    /// met first. Where two floors overlap a few centimetres apart the brain
    /// then planned from one while the body stood on the other, and was sent
    /// at an edge the body's floor does not have (seen on two levels). A floor the
    /// point is not over counts <see cref="BesideFloorM"/> further off: a
    /// parachutist was put on a sliver of the next tile 0.16 m
    /// beside it, a hair nearer in height than the floor under it, and could
    /// not walk off it.
    /// </remarks>
    public bool Floor(Vector3 at, out long polygon, out Vector3 floor, float across = 1.5f, float below = 2.5f, float above = 0.5f) =>
        Floor(at, out polygon, out floor, _filter, across, below, above);

    private bool Floor(Vector3 at, out long polygon, out Vector3 floor, IDtQueryFilter filter, float across = 1.5f, float below = 2.5f, float above = 0.5f)
    {
        float middle = (above - below) / 2f, half = (above + below) / 2f;
        Scratch s = _scratch.Value!;
        RcVec3f feet = ToRecast(at);
        s.Query.QueryPolygons(ToRecast(at + new Vector3(0, 0, middle)), new RcVec3f(across, half, across), filter, s.Near, out int count, s.Near.Length);
        const float eps = 1e-3f;
        float minY = feet.Y - below - eps, maxY = feet.Y + above + eps, maxAcross = across + eps;
        polygon = 0;
        floor = default;
        float best = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            if (!s.Query.ClosestPointOnPoly(s.Near[i], feet, out RcVec3f found, out bool over).Succeeded())
                continue;
            // DotRecast's QueryPolygonsInTile clamps qmin/qmax into tile bounds before BV overlap testing,
            // so boxes outside a tile still return boundary polygons unless filtered against the query box.
            if (found.Y < minY || found.Y > maxY
                || MathF.Abs(found.X - feet.X) > maxAcross || MathF.Abs(found.Z - feet.Z) > maxAcross)
                continue;
            float d = over ? (found.Y - feet.Y) * (found.Y - feet.Y) : RcVec3f.DistanceSquared(found, feet) + BesideFloorM * BesideFloorM;
            if (d < best)
            {
                best = d;
                polygon = s.Near[i];
                floor = FromRecast(found);
            }
        }
        return polygon != 0;
    }

    /// <summary>The length of the walk from one floor point to another, or infinity if there is no way.</summary>
    public float WalkLength(Vector3 from, Vector3 to) => WalkLength(from, to, null, allowBreachable: false);

    public float WalkLength(Vector3 from, Vector3 to, NavOverlaySnapshot? overlay, bool allowBreachable = false)
    {
        if (overlay is not { NeedsFilter: true })
        {
            if (!Floor(from, out long start, out Vector3 a, across: 2f, below: 3f, above: 1f)
                || !Floor(to, out long end, out Vector3 b, across: 2f, below: 3f, above: 1f))
                return float.PositiveInfinity;
            int count = SearchWalk(start, end, a, b, null);
            if (count == 0)
                return float.PositiveInfinity;
            _query.FindStraightPath(ToRecast(a), ToRecast(b), _path, count, _straight, out int corners, _straight.Length, 0);
            float length = 0;
            for (int i = 1; i < corners; i++)
                length += RcVec3f.Distance(_straight[i - 1].pos, _straight[i].pos);
            return length;
        }
        if (!Floor(from, out long sPoly, out Vector3 sa, _filter, across: 2f, below: 3f, above: 1f))
            return float.PositiveInfinity;
        IDtQueryFilter filter = FilterFor(overlay, sPoly, allowBreachable);
        if (!Floor(to, out long ePoly, out Vector3 sb, filter, across: 2f, below: 3f, above: 1f))
            return float.PositiveInfinity;
        int cnt = SearchWalk(sPoly, ePoly, sa, sb, overlay, allowBreachable);
        if (cnt == 0)
            return float.PositiveInfinity;
        _query.FindStraightPath(ToRecast(sa), ToRecast(sb), _path, cnt, _straight, out int c, _straight.Length, 0);
        float len = 0;
        for (int i = 1; i < c; i++)
            len += RcVec3f.Distance(_straight[i - 1].pos, _straight[i].pos);
        return len;
    }

    public void Write(BinaryWriter w)
    {
        w.Write(BuiltFor.Radius);
        w.Write(BuiltFor.Height);
        w.Write(BuiltFor.Climb);
        w.Write(BuiltFor.MaxDrop);
        w.Write(BuiltFor.CellSize);
        using MemoryStream buffer = new();
        using (BinaryWriter inner = new(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
            new DtMeshSetWriter().Write(inner, Mesh, RcByteOrder.LITTLE_ENDIAN, false);
        w.Write(buffer.Length);
        w.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static NavMap Read(BinaryReader r)
    {
        Body body = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        long length = r.ReadInt64();
        byte[] bytes = r.ReadBytes(checked((int)length));
        using BinaryReader inner = new(new MemoryStream(bytes));
        return new NavMap(new DtMeshSetReader().Read(inner), body);
    }

    // ---- Queries for the brain and the bodies. Heights are always the feet's. ----

    /// <summary>The floor a body standing at <paramref name="feet"/> is on: from 1.5 m under its feet to 2 m over them, within a metre sideways.</summary>
    public bool PolygonAt(Vector3 feet, out long polygon, out Vector3 floor) =>
        Floor(feet, out polygon, out floor, across: 1f, below: 1.5f, above: 2f);

    /// <summary>
    /// Whether one can walk (drops and all) from a polygon to the main ground: the largest part of the map that can be gone
    /// about in both ways. False on an island and in a pit.
    /// </summary>
    public bool LeadsToMainGround(long polygon) => _graph.Value is { } g && g.Index.TryGetValue(polygon, out int place) && g.LeadsToMain[place];

    /// <summary>Whether a body could stand at a point: there is a floor right under it, near that height.</summary>
    public bool Standable(Vector3 feet) => Standable(feet, null);

    public bool Standable(Vector3 feet, NavOverlaySnapshot? overlay)
    {
        if (overlay is { IsEmpty: false } && overlay.PointBlocked(feet, BuiltFor.Radius))
            return false;
        IDtQueryFilter filter = FilterFor(overlay);
        if (!Floor(feet, out _, out Vector3 floor, filter, across: 0.3f, below: 1f, above: 1f))
            return false;
        return MathF.Abs(floor.X - feet.X) < 0.05f && MathF.Abs(floor.Y - feet.Y) < 0.05f;
    }

    /// <summary>The nearest floor to a point, within <paramref name="reach"/> sideways and 4 m up or down.</summary>
    public bool Snap(Vector3 point, float reach, out Vector3 floor) => Snap(point, reach, out floor, null);

    public bool Snap(Vector3 point, float reach, out Vector3 floor, NavOverlaySnapshot? overlay)
    {
        IDtQueryFilter filter = FilterFor(overlay);
        return Floor(point, out _, out floor, filter, across: reach, below: 4f, above: 4f);
    }

    /// <summary>Whether a body can walk in a straight line along the floor from one point to another.</summary>
    public bool StraightWalk(Vector3 from, Vector3 to) => StraightWalk(from, to, null);

    public bool StraightWalk(Vector3 from, Vector3 to, NavOverlaySnapshot? overlay)
    {
        if (!PolygonAt(from, out long start, out Vector3 a))
            return false;
        if (overlay is { IsEmpty: false } && overlay.SegmentIntersectsBlocked(from, to, BuiltFor.Radius))
            return false;
        IDtQueryFilter filter = FilterFor(overlay, start);
        Scratch s = _scratch.Value!;
        Vector3 end = new(to.X, to.Y, a.Z);
        s.Query.Raycast(start, ToRecast(a), ToRecast(end), filter, out float t, out _, s.Path, out int count, s.Path.Length);
        if (t < 0.999f)
            return false;
        // From dry floor, a straight line into water is no walk: the route decides whether to swim.
        if (AreaOf(start) != SwimArea)
            for (int i = 0; i < count; i++)
            {
                Mesh.GetTileAndPolyByRefUnsafe(s.Path[i], out _, out DtPoly crossed);
                if (crossed.GetArea() == SwimArea)
                    return false;
            }
        // Got there along this floor: is it the same floor the target is on?
        if (count > 0 && !float.IsNaN(to.Z) && Mesh.GetTileAndPolyByRef(s.Path[count - 1], out DtMeshTile tile, out DtPoly poly).Succeeded()
            && Mesh.GetPolyHeight(tile, poly, ToRecast(to), out float h))
            return MathF.Abs(h - to.Z) < 1.5f;
        return true;
    }

    /// <summary>A route from one point to another as its corners (the first is the next to walk to); false if there is no full route.</summary>
    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> corners) =>
        FindPath(from, to, corners, CancellationToken.None, null);

    /// <summary>A route from one point to another as its corners (the first is the next to walk to), cancellable via <paramref name="ct"/>.</summary>
    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> corners, CancellationToken ct) =>
        FindPath(from, to, corners, ct, null);

    /// <summary>
    /// A route from one point to another respecting runtime <paramref name="overlay"/> barriers and dynamic obstacles.
    /// <paramref name="taste"/>, when given, says how many times its length a stretch counts at a place (1 or more):
    /// one walker's likes and dislikes, so that two of them need not take the same way.
    /// </summary>
    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> corners, CancellationToken ct, NavOverlaySnapshot? overlay, bool allowBreachable = false, float breachableCost = 200f,
        Func<Vector2, float>? taste = null)
    {
        corners.Clear();
        if (ct.IsCancellationRequested)
            return false;
        if (!PolygonAt(from, out long start, out Vector3 a))
            return false;
        IDtQueryFilter filter = FilterFor(overlay, start, allowBreachable, breachableCost);
        if (!Floor(to, out long end, out Vector3 b, filter, across: 2f, below: 3f, above: 1.5f))
            return false;
        // Different islands: no route, whatever a search would cover.
        Graph g = _graph.Value;
        if (g.Index.TryGetValue(start, out int fromPlace) && g.Index.TryGetValue(end, out int toPlace)
            && (g.Island[fromPlace] != g.Island[toPlace] || g.Group[fromPlace] < g.Group[toPlace]))
            return false;
        Scratch s = _scratch.Value!;
        int count = SearchWalk(start, end, a, b, overlay, allowBreachable, breachableCost, taste);
        if (ct.IsCancellationRequested || count == 0)
            return false;
        s.Query.FindStraightPath(ToRecast(a), ToRecast(b), s.Path, count, s.Straight, out int n, s.Straight.Length, 0);
        for (int i = 1; i < n; i++)
            corners.Add(FromRecast(s.Straight[i].pos));
        if (corners.Count == 0)
            corners.Add(b);
        overlay?.KeepInside(a, corners);
        return true;
    }

    /// <summary>When a direct route is blocked by a breachable barrier, returns its linked <c>ObjectiveId</c>.</summary>
    public int? FindBlockingObjective(Vector3 from, Vector3 to, NavOverlaySnapshot? overlay)
    {
        if (overlay is null || overlay.BreachablePolyObjectives.Count == 0)
            return null;
        if (!PolygonAt(from, out long start, out Vector3 a))
            return null;
        OverlayFilter filter = new(overlay, start, allowBreachable: true);
        if (!Floor(to, out long end, out Vector3 b, filter, across: 2f, below: 3f, above: 1.5f))
            return null;
        Scratch s = _scratch.Value!;
        int count = SearchWalk(start, end, a, b, overlay, allowBreachable: true);
        if (count == 0)
            return null;
        for (int i = 0; i < count; i++)
            if (overlay.BreachablePolyObjectives.TryGetValue(s.Path[i], out int objId))
                return objId;
        return null;
    }

    /// <summary>
    /// Moves a body along the floor it is on toward a point, stopping at walls
    /// and edges (a drop is taken with <see cref="DropAt"/>). Returns where it
    /// ends up, on the floor; <paramref name="polygon"/> follows it (0 to look it up).
    /// </summary>
    public Vector3 Move(Vector3 from, Vector3 to, ref long polygon) =>
        Move(from, to, ref polygon, null);

    public Vector3 Move(Vector3 from, Vector3 to, ref long polygon, NavOverlaySnapshot? overlay)
    {
        Scratch s = _scratch.Value!;
        if (polygon == 0 || !Mesh.IsValidPolyRef(polygon))
        {
            if (!PolygonAt(from, out polygon, out Vector3 snapped))
                return from;
            from = snapped;
        }
        long startPoly = polygon;
        // Every polygon a barrier touches is marked whole, for routes, and a polygon can reach far past the barrier:
        // walking stopped up to 11 m short of a gate (live, 2026-12-21). A body stops at the box itself, below.
        IDtQueryFilter filter = overlay is { NeedsFilter: true } ? new OverlayFilter(overlay.WithoutAreas, startPoly) : _filter;
        s.Query.MoveAlongSurface(startPoly, ToRecast(from), ToRecast(new Vector3(to.X, to.Y, from.Z)), filter, out RcVec3f result, s.Visited, out int visited, s.Visited.Length);
        long endPoly = visited > 0 ? s.Visited[visited - 1] : startPoly;
        float height = result.Y;
        if (s.Query.GetPolyHeight(endPoly, result, out float h).Succeeded())
            height = h;
        Vector3 moved = new(result.X, result.Z, height);

        if (overlay is { ActiveVolumes.Count: > 0 } && !overlay.PointBlocked(from, BuiltFor.Radius)
            && (overlay.PointBlocked(moved, BuiltFor.Radius) || overlay.SegmentIntersectsBlocked(from, moved, BuiltFor.Radius)))
        {
            Vector3 slideX = new(moved.X, from.Y, from.Z);
            Vector3 slideY = new(from.X, moved.Y, from.Z);
            Vector3? chosen = !overlay.PointBlocked(slideX, BuiltFor.Radius) && !overlay.SegmentIntersectsBlocked(from, slideX, BuiltFor.Radius) ? slideX
                : !overlay.PointBlocked(slideY, BuiltFor.Radius) && !overlay.SegmentIntersectsBlocked(from, slideY, BuiltFor.Radius) ? slideY
                : null;
            if (chosen is { } slide)
            {
                s.Query.MoveAlongSurface(startPoly, ToRecast(from), ToRecast(slide), filter, out result, s.Visited, out visited, s.Visited.Length);
                endPoly = visited > 0 ? s.Visited[visited - 1] : startPoly;
                height = result.Y;
                if (s.Query.GetPolyHeight(endPoly, result, out h).Succeeded())
                    height = h;
                moved = new(result.X, result.Z, height);
                if (overlay.PointBlocked(moved, BuiltFor.Radius) || overlay.SegmentIntersectsBlocked(from, moved, BuiltFor.Radius))
                    moved = from;
            }
            else
            {
                moved = from;
                endPoly = startPoly;
            }
        }

        polygon = endPoly;
        return moved;
    }

    /// <summary>
    /// A drop link starting within 0.8 m of the feet, at their height, going
    /// nearly straight the way the body is heading (within about 45°): where
    /// it lands. Looser, a body sliding along the edge of a staircase lined
    /// with short drops stepped off it sideways, again and again (a sandbox
    /// match, 2026-11-17).
    /// </summary>
    public bool DropAt(Vector3 feet, Vector2 heading, out Vector3 landing) => LinkAt(feet, heading, out _, out landing, out _, walkOffOnly: true);

    /// <summary>The area id the map build gives a drop link: a body steps off a ledge.</summary>
    public const byte DropArea = 5;

    /// <summary>The area id the map build gives a jump link (a drop's is 5): a body jumps it rather than steps off.</summary>
    public const byte JumpArea = 6;

    /// <summary>A ladder or other climb: an off-mesh link from its foot to where a climber steps off at the top, two-way unless built one-way.</summary>
    public const byte LadderArea = 7;

    /// <summary>A vault or mantle over low cover: an off-mesh link across a thin obstacle, one each way.</summary>
    public const byte VaultArea = 8;

    /// <summary>Swimmable water: walkable-equivalent polygons on the water's surface, dearer to route through than dry floor.</summary>
    public const byte SwimArea = 9;

    /// <summary>Whether a link of <paramref name="area"/> is one a body walks into and comes out of at the far end (a drop, a jump, or a map's own link), not one it takes with a traversal step of its own (a ladder, a vault).</summary>
    public static bool IsWalkOffLink(byte area) => area is not (LadderArea or VaultArea);

    /// <summary>As <see cref="DropAt"/>, with the link's start and its area id (<see cref="JumpArea"/> for a jump).</summary>
    public bool LinkAt(Vector3 feet, Vector2 heading, out Vector3 start, out Vector3 landing, out byte area) =>
        LinkAt(feet, heading, out start, out landing, out area, walkOffOnly: false);

    private bool LinkAt(Vector3 feet, Vector2 heading, out Vector3 start, out Vector3 landing, out byte area, bool walkOffOnly)
    {
        start = default;
        area = 0;
        landing = default;
        Graph g = _graph.Value;
        float best = 0.8f * 0.8f;
        bool found = false;
        foreach (int i in g.DropsNear(feet))
        {
            if (walkOffOnly && !IsWalkOffLink(g.DropAreas[i]))
                continue;
            (Vector3 from, Vector3 end) = g.Drops[i];
            float d = (from.X - feet.X) * (from.X - feet.X) + (from.Y - feet.Y) * (from.Y - feet.Y);
            if (d > best || MathF.Abs(from.Z - feet.Z) > 1f)
                continue;
            Vector2 across = new(end.X - feet.X, end.Y - feet.Y);
            if (heading.LengthSquared() > 1e-6f && across.LengthSquared() > 1e-6f && Vector2.Dot(Vector2.Normalize(across), Vector2.Normalize(heading)) < 0.7f)
                continue;
            best = d;
            start = from;
            landing = end;
            area = g.DropAreas[i];
            found = true;
        }
        return found;
    }

    // ---- Typed traversal links and areas: ladders, vaults, swimming. ----

    /// <summary>How many off-mesh links the map has in use.</summary>
    public int LinkCount => _graph.Value.Drops.Count;

    /// <summary>Link <paramref name="index"/> as built (start to end); <paramref name="reversed"/> for a two-way link taken from its far end.</summary>
    public TraversalLink Link(int index, bool reversed = false)
    {
        Graph g = _graph.Value;
        (Vector3 a, Vector3 b) = g.Drops[index];
        return reversed && g.DropBidir[index]
            ? new TraversalLink(index, g.DropAreas[index], b, a, true, g.DropRadius[index])
            : new TraversalLink(index, g.DropAreas[index], a, b, g.DropBidir[index], g.DropRadius[index]);
    }

    /// <summary>Every link in use of <paramref name="area"/>, as built.</summary>
    public IEnumerable<TraversalLink> Links(byte area)
    {
        Graph g = _graph.Value;
        for (int i = 0; i < g.Drops.Count; i++)
            if (g.DropAreas[i] == area)
                yield return Link(i);
    }

    /// <summary>Whether any polygon or link in use has <paramref name="area"/> (a map built without ladders, vaults or water has none of theirs).</summary>
    public bool HasArea(byte area) => Array.IndexOf(_graph.Value.Area, area) >= 0;

    /// <summary>A polygon's area id (0 for floor, or a typed area).</summary>
    public byte AreaOf(long polygon) =>
        polygon != 0 && Mesh.GetTileAndPolyByRef(polygon, out _, out DtPoly poly).Succeeded() ? (byte)poly.GetArea() : (byte)0;

    /// <summary>Whether the floor a body at <paramref name="feet"/> stands on is swimmable water.</summary>
    public bool InWater(Vector3 feet) => PolygonAt(feet, out long polygon, out _) && AreaOf(polygon) == SwimArea;

    /// <summary>
    /// The typed link nearest the feet that starts there: within <paramref name="reach"/>
    /// metres sideways and <paramref name="heightTolerance"/> up or down of its start (a
    /// two-way link from either end, turned to start there), of an area <paramref name="area"/>
    /// accepts (every area when null), and, when <paramref name="heading"/> is given, going
    /// across within <paramref name="minDot"/> of it (a straight-up ladder has no across
    /// and passes any heading).
    /// </summary>
    public bool TraversalLinkAt(Vector3 feet, float reach, out TraversalLink link, Func<byte, bool>? area = null,
        Vector2 heading = default, float minDot = -2f, float heightTolerance = 1f)
    {
        link = default;
        Graph g = _graph.Value;
        float best = reach * reach;
        bool found = false;
        Vector2 dir = heading.LengthSquared() > 1e-6f ? Vector2.Normalize(heading) : default;
        foreach (int i in g.DropsNear(feet))
        {
            if (area is not null && !area(g.DropAreas[i]))
                continue;
            for (int end = 0; end < (g.DropBidir[i] ? 2 : 1); end++)
            {
                TraversalLink candidate = Link(i, reversed: end == 1);
                Vector3 from = candidate.Start;
                float d = (from.X - feet.X) * (from.X - feet.X) + (from.Y - feet.Y) * (from.Y - feet.Y);
                if (d > best || MathF.Abs(from.Z - feet.Z) > heightTolerance)
                    continue;
                Vector2 across = candidate.Across;
                if (dir != default && across.LengthSquared() > 0.04f && Vector2.Dot(Vector2.Normalize(across), dir) < minDot)
                    continue;
                best = d;
                link = candidate;
                found = true;
            }
        }
        return found;
    }

    /// <summary>
    /// The typed link a route takes from corner <paramref name="from"/> to corner <paramref name="to"/>:
    /// one starting within <paramref name="tolerance"/> of the first and ending within it of the
    /// second (a two-way link either way round), of an area <paramref name="area"/> accepts.
    /// </summary>
    public bool TraversalLinkBetween(Vector3 from, Vector3 to, float tolerance, out TraversalLink link, Func<byte, bool>? area = null)
    {
        link = default;
        Graph g = _graph.Value;
        float t2 = tolerance * tolerance;
        foreach (int i in g.DropsNear(from))
        {
            if (area is not null && !area(g.DropAreas[i]))
                continue;
            for (int end = 0; end < (g.DropBidir[i] ? 2 : 1); end++)
            {
                TraversalLink candidate = Link(i, reversed: end == 1);
                if (Vector3.DistanceSquared(candidate.Start, from) <= t2 && Vector3.DistanceSquared(candidate.End, to) <= t2)
                {
                    link = candidate;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// The nearest point of dry floor (not <see cref="SwimArea"/>) to <paramref name="from"/>
    /// within <paramref name="reach"/>, sampled in 16 directions at 1.5 m steps; with
    /// <paramref name="away"/> set, points toward it count further off (a shore away from the shooter wins).
    /// </summary>
    public bool NearestShore(Vector3 from, float reach, out Vector3 shore, Vector2 away = default)
    {
        shore = default;
        float best = float.MaxValue;
        Vector2 awayDir = away.LengthSquared() > 1e-6f ? Vector2.Normalize(away) : default;
        for (int k = 0; k < 16; k++)
        {
            float yaw = k * MathF.Tau / 16f;
            Vector2 dir = new(MathF.Cos(yaw), MathF.Sin(yaw));
            for (float r = 1.5f; r <= reach; r += 1.5f)
            {
                Vector3 probe = new(from.X + dir.X * r, from.Y + dir.Y * r, from.Z);
                if (!Floor(probe, out long polygon, out Vector3 floor, across: 0.6f, below: 2.5f, above: 1.5f) || AreaOf(polygon) == SwimArea)
                    continue;
                float score = r * (awayDir == default ? 1f : 1.5f - 0.5f * Vector2.Dot(dir, awayDir));
                if (score < best)
                {
                    best = score;
                    shore = floor;
                }
                break;
            }
        }
        return best < float.MaxValue;
    }

    /// <summary>Walking distances from every polygon to a target, and the way to go from each: shared by everyone heading there.</summary>
    public FlowField BuildFlowField(Vector3 target, Func<Vector2, Vector3> ground, NavOverlaySnapshot? overlay = null) =>
        new NavFlowField(this, _graph.Value, target, ground, overlay);

    /// <summary>The polygons in use; worked out again after some are switched off (<see cref="KeepReachable"/>, <see cref="KeepWithin"/>: offline, before the map is shared).</summary>
    private Lazy<Graph> _graph;

    // ---- For the map tool and the recorder: the polygons in use as places. ----

    /// <summary>How many polygons are in use (offline analysis numbers them 0 to this).</summary>
    public int Places => _graph.Value.Refs.Length;

    /// <summary>The middle of polygon <paramref name="place"/>, on its floor.</summary>
    public Vector3 PlaceCentre(int place) => _graph.Value.Centre[place];

    /// <summary>Whether a place is a drop link rather than a floor.</summary>
    public bool IsDrop(int place) => Mesh.GetTileAndPolyByRef(_graph.Value.Refs[place], out _, out DtPoly poly).Succeeded()
        && poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION;

    /// <summary>The place a body standing at <paramref name="feet"/> is on, or -1.</summary>
    public int PlaceAt(Vector3 feet) =>
        PolygonAt(feet, out long polygon, out _) && _graph.Value.Index.TryGetValue(polygon, out int place) ? place : -1;

    /// <summary>
    /// Walking distance from a start to every place (infinity where it cannot
    /// be walked to), off drops but never back up them. For offline use.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public float[] DistancesFrom(Vector3 start)
    {
        Graph g = _graph.Value;
        float[] distance = new float[g.Refs.Length];
        Array.Fill(distance, float.PositiveInfinity);
        int first = PlaceAt(start);
        if (first < 0)
            return distance;
        PriorityQueue<int, float> open = new();
        distance[first] = 0;
        open.Enqueue(first, 0);
        while (open.TryDequeue(out int u, out float du))
        {
            if (du > distance[u])
                continue;
            for (int k = g.OutStart[u]; k < g.OutStart[u + 1]; k++)
            {
                int v = g.OutTo[k];
                float dv = du + g.OutCost[k];
                if (dv >= distance[v])
                    continue;
                distance[v] = dv;
                open.Enqueue(v, dv);
            }
        }
        return distance;
    }

    /// <summary>
    /// The floors from above, on a grid of square cells: for each cell the
    /// highest floor in use and the lowest (NaN where there is none), and the
    /// starts of the drop links. For pictures and the replay viewer.
    /// </summary>
    public (float[] Top, float[] Low, List<Vector3> Drops) FloorsFromAbove(Vector2 origin, float cell, int width, int height)
    {
        float[] top = new float[width * height], low = new float[width * height];
        Array.Fill(top, float.NaN);
        Array.Fill(low, float.NaN);
        List<Vector3> drops = [];
        int CellX(float x) => (int)MathF.Floor((x - origin.X) / cell);
        int CellY(float y) => (int)MathF.Floor((y - origin.Y) / cell);
        for (int t = 0; t < Mesh.GetMaxTiles(); t++)
        {
            if (Mesh.GetTile(t)?.data is not { header: not null } data)
                continue;
            for (int p = 0; p < data.header.polyCount; p++)
            {
                DtPoly poly = data.polys[p];
                if (!InUse(poly))
                    continue;
                Vector3 V(int k) => FromRecast(new RcVec3f(data.verts[poly.verts[k] * 3], data.verts[poly.verts[k] * 3 + 1], data.verts[poly.verts[k] * 3 + 2]));
                if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                {
                    drops.Add(V(0));
                    continue;
                }
                for (int k = 2; k < poly.vertCount; k++)
                {
                    Vector3 a = V(0), b = V(k - 1), c = V(k);
                    int x0 = Math.Max(0, CellX(MathF.Min(a.X, MathF.Min(b.X, c.X)))), x1 = Math.Min(width - 1, CellX(MathF.Max(a.X, MathF.Max(b.X, c.X))));
                    int y0 = Math.Max(0, CellY(MathF.Min(a.Y, MathF.Min(b.Y, c.Y)))), y1 = Math.Min(height - 1, CellY(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
                    float d = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                    if (MathF.Abs(d) < 1e-6f)
                        continue;
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                        {
                            Vector2 q = new(origin.X + (x + 0.5f) * cell, origin.Y + (y + 0.5f) * cell);
                            float u = ((b.X - q.X) * (c.Y - q.Y) - (b.Y - q.Y) * (c.X - q.X)) / d;
                            float v = ((c.X - q.X) * (a.Y - q.Y) - (c.Y - q.Y) * (a.X - q.X)) / d;
                            if (u < 0 || v < 0 || u + v > 1)
                                continue;
                            float z = u * a.Z + v * b.Z + (1 - u - v) * c.Z;
                            int i = y * width + x;
                            top[i] = float.IsNaN(top[i]) ? z : MathF.Max(top[i], z);
                            low[i] = float.IsNaN(low[i]) ? z : MathF.Min(low[i], z);
                        }
                }
            }
        }
        return (top, low, drops);
    }

    /// <summary>The polygons in use as a graph: an index for each, its centre, its ways out and in (drops one way), and the drop links by place.</summary>
    internal sealed class Graph
    {
        public readonly long[] Refs;
        public readonly Dictionary<long, int> Index = [];
        public readonly Vector3[] Centre;
        /// <summary>Each place's Recast area id (0 floor, <see cref="DropArea"/>.. <see cref="SwimArea"/> for the typed ones).</summary>
        public readonly byte[] Area;
        public readonly int[] InStart;
        public readonly int[] InFrom;
        /// <summary>Each way in, weighed by <see cref="NavTraversal.Default"/> (the plain centre-to-centre length times the two places' mean area cost).</summary>
        public readonly float[] InCost;
        /// <summary>Each way in's plain centre-to-centre length, for a world with costs of its own.</summary>
        public readonly float[] InLength;
        public readonly int[] OutStart;
        public readonly int[] OutTo;
        public readonly float[] OutCost;
        /// <summary>
        /// For the route search (<see cref="Search"/>): where each way out crosses into the next polygon, and the slot it
        /// comes into there. A polygon come into over a tile's border has one more slot for each side but the first, as
        /// Detour keeps them apart; slots up to the number of polygons are the polygons themselves.
        /// </summary>
        public readonly RcVec3f[] OutAt;
        public readonly int[] OutSlot;
        public readonly int Slots;
        /// <summary>Each polygon's tile and data, for Detour's filters.</summary>
        public readonly DtMeshTile[] Tiles;
        public readonly DtPoly[] Polys;
        public readonly List<(Vector3 Start, Vector3 End)> Drops = [];
        /// <summary>Each link's area id, by <see cref="Drops"/> index (what kind of link the map build made it: <see cref="JumpArea"/> for a jump).</summary>
        public readonly List<byte> DropAreas = [];
        /// <summary>Each link's two-wayness and radius, by <see cref="Drops"/> index.</summary>
        public readonly List<bool> DropBidir = [];
        public readonly List<float> DropRadius = [];
        /// <summary>Each link's place, by <see cref="Drops"/> index.</summary>
        public readonly List<int> DropPlace = [];
        private readonly Dictionary<long, List<int>> _dropCells = [];
        /// <summary>
        /// Each polygon's island: polygons joined by any link, either way
        /// (2026-12-02). No route joins two islands, so a route search between
        /// them is answered at once instead of searching the whole mesh (one
        /// toward an enemy on Elk Bay's unreachable bay floor took 1.5–3 s).
        /// </summary>
        public readonly int[] Island;
        /// <summary>
        /// Each polygon's strongly connected group, numbered as Tarjan's
        /// algorithm finishes them (2026-12-02): a link between two groups
        /// always runs from a higher number to a lower one, so a route from a
        /// polygon whose number is lower than the target's cannot exist (a
        /// floor reached only by one-way drops, seen from below it). On Elk
        /// Bay such a search covered the mesh for 1.4–2.5 s in one tick.
        /// </summary>
        public readonly int[] Group;
        /// <summary>Whether each polygon has a way to the largest group by floor (<see cref="LeadsToMainGround"/>).</summary>
        public readonly bool[] LeadsToMain;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public Graph(NavMap nav)
        {
            DtNavMesh mesh = nav.Mesh;
            List<long> refs = [];
            for (int t = 0; t < mesh.GetMaxTiles(); t++)
            {
                DtMeshTile? tile = mesh.GetTile(t);
                if (tile?.data?.header is not { } header)
                    continue;
                long baseRef = mesh.GetPolyRefBase(tile);
                for (int p = 0; p < header.polyCount; p++)
                {
                    if (!InUse(tile.data.polys[p]))
                        continue;
                    long r = baseRef | (long)p;
                    Index[r] = refs.Count;
                    refs.Add(r);
                    if (tile.data.polys[p].GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                    {
                        DtPoly poly = tile.data.polys[p];
                        Vector3 a = FromRecast(new RcVec3f(tile.data.verts[poly.verts[0] * 3], tile.data.verts[poly.verts[0] * 3 + 1], tile.data.verts[poly.verts[0] * 3 + 2]));
                        Vector3 b = FromRecast(new RcVec3f(tile.data.verts[poly.verts[1] * 3], tile.data.verts[poly.verts[1] * 3 + 1], tile.data.verts[poly.verts[1] * 3 + 2]));
                        bool bidir = false;
                        float radius = 0.3f;
                        if (tile.data.offMeshCons is { } cons)
                            foreach (DtOffMeshConnection con in cons)
                                if (con.poly == p)
                                {
                                    bidir = (con.flags & DtDetour.DT_OFFMESH_CON_BIDIR) != 0;
                                    radius = con.rad;
                                    break;
                                }
                        int drop = Drops.Count;
                        Drops.Add((a, b));
                        DropAreas.Add((byte)poly.GetArea());
                        DropBidir.Add(bidir);
                        DropRadius.Add(radius);
                        DropPlace.Add(refs.Count - 1);
                        AddCell(a, drop);
                        if (bidir)
                            AddCell(b, drop); // found from either end
                    }
                }
            }
            Refs = [.. refs];
            Centre = new Vector3[Refs.Length];
            Area = new byte[Refs.Length];
            Tiles = new DtMeshTile[Refs.Length];
            Polys = new DtPoly[Refs.Length];
            List<(int From, int To, float Cost)> edges = [];
            List<int> sides = [];
            for (int i = 0; i < Refs.Length; i++)
            {
                Centre[i] = FromRecast(mesh.GetPolyCenter(Refs[i]));
                mesh.GetTileAndPolyByRefUnsafe(Refs[i], out DtMeshTile tile, out DtPoly poly);
                Area[i] = (byte)poly.GetArea();
                Tiles[i] = tile;
                Polys[i] = poly;
                for (int link = poly.firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
                {
                    if (!Index.TryGetValue(tile.links[link].refs, out int to))
                        continue;
                    edges.Add((i, to, 0));
                    sides.Add(tile.links[link].side == 0xff ? 0 : tile.links[link].side >> 1);
                }
            }
            int[] parent = new int[Refs.Length];
            for (int i = 0; i < parent.Length; i++)
                parent[i] = i;
            int Root(int i)
            {
                while (parent[i] != i)
                    i = parent[i] = parent[parent[i]];
                return i;
            }
            foreach ((int from, int to, float _) in edges)
                parent[Root(from)] = Root(to);
            Island = new int[Refs.Length];
            for (int i = 0; i < Island.Length; i++)
                Island[i] = Root(i);
            // Ways in to each polygon, for walking distances back from a target.
            InStart = new int[Refs.Length + 1];
            foreach ((int _, int to, float _) in edges)
                InStart[to + 1]++;
            for (int i = 0; i < Refs.Length; i++)
                InStart[i + 1] += InStart[i];
            InFrom = new int[edges.Count];
            InCost = new float[edges.Count];
            InLength = new float[edges.Count];
            NavTraversal costs = NavTraversal.Default;
            int[] fill = (int[])InStart.Clone();
            foreach ((int from, int to, float _) in edges)
            {
                int k = fill[to]++;
                InFrom[k] = from;
                InLength[k] = Vector3.Distance(Centre[from], Centre[to]);
                InCost[k] = InLength[k] * (costs.Cost(Area[from]) + costs.Cost(Area[to])) * 0.5f;
            }
            // And ways out, for walking distances forward from a place.
            OutStart = new int[Refs.Length + 1];
            foreach ((int from, int _, float _) in edges)
                OutStart[from + 1]++;
            for (int i = 0; i < Refs.Length; i++)
                OutStart[i + 1] += OutStart[i];
            OutTo = new int[edges.Count];
            OutCost = new float[edges.Count];
            OutAt = new RcVec3f[edges.Count];
            OutSlot = new int[edges.Count];
            Portals portals = new(mesh);
            Dictionary<(int, int), int> further = [];
            Slots = Refs.Length;
            // Each polygon's ways out are listed together and in the mesh's own order: the search meets them in it.
            for (int k = 0; k < edges.Count; k++)
            {
                (int from, int to, float _) = edges[k];
                OutTo[k] = to;
                OutCost[k] = Vector3.Distance(Centre[from], Centre[to]) * (costs.Cost(Area[from]) + costs.Cost(Area[to])) * 0.5f;
                OutAt[k] = portals.Middle(Refs[from], Tiles[from], Polys[from], Refs[to], Tiles[to], Polys[to], out RcVec3f middle) ? middle : ToRecast(Centre[to]);
                OutSlot[k] = to;
                if (sides[k] != 0 && !further.TryGetValue((to, sides[k]), out OutSlot[k]))
                    further[(to, sides[k])] = OutSlot[k] = Slots++;
            }
            Group = Tarjan(Refs.Length, OutStart, OutTo);
            LeadsToMain = new bool[Refs.Length];
            if (Refs.Length == 0)
                return;
            int main = Group.GroupBy(g => g).MaxBy(g => g.Count())!.Key;
            Queue<int> reached = new();
            for (int i = 0; i < Refs.Length; i++)
                if (Group[i] == main)
                {
                    LeadsToMain[i] = true;
                    reached.Enqueue(i);
                }
            while (reached.TryDequeue(out int at))
                for (int k = InStart[at]; k < InStart[at + 1]; k++)
                    if (!LeadsToMain[InFrom[k]])
                    {
                        LeadsToMain[InFrom[k]] = true;
                        reached.Enqueue(InFrom[k]);
                    }
        }

        /// <summary>Strongly connected groups, iteratively (no recursion on a 60,000-polygon mesh), numbered in the order they finish.</summary>
        private static int[] Tarjan(int n, int[] outStart, int[] outTo)
        {
            int[] index = new int[n], low = new int[n], group = new int[n], edge = new int[n];
            bool[] onStack = new bool[n];
            Array.Fill(index, -1);
            Stack<int> stack = new(), call = new();
            int next = 0, groups = 0;
            for (int root = 0; root < n; root++)
            {
                if (index[root] >= 0)
                    continue;
                call.Push(root);
                index[root] = low[root] = next++;
                edge[root] = outStart[root];
                stack.Push(root);
                onStack[root] = true;
                while (call.Count > 0)
                {
                    int v = call.Peek();
                    if (edge[v] < outStart[v + 1])
                    {
                        int w = outTo[edge[v]++];
                        if (index[w] < 0)
                        {
                            index[w] = low[w] = next++;
                            edge[w] = outStart[w];
                            stack.Push(w);
                            onStack[w] = true;
                            call.Push(w);
                        }
                        else if (onStack[w])
                            low[v] = Math.Min(low[v], index[w]);
                        continue;
                    }
                    call.Pop();
                    if (call.Count > 0)
                        low[call.Peek()] = Math.Min(low[call.Peek()], low[v]);
                    if (low[v] != index[v])
                        continue;
                    int x;
                    do
                    {
                        x = stack.Pop();
                        onStack[x] = false;
                        group[x] = groups;
                    }
                    while (x != v);
                    groups++;
                }
            }
            return group;
        }

        private static long Cell(Vector3 p) => ((long)MathF.Floor(p.X / 4f) << 32) ^ (uint)(int)MathF.Floor(p.Y / 4f);

        private void AddCell(Vector3 at, int drop)
        {
            long cell = Cell(at);
            if (!_dropCells.TryGetValue(cell, out List<int>? list))
                _dropCells[cell] = list = [];
            if (!list.Contains(drop))
                list.Add(drop);
        }

        public IEnumerable<int> DropsNear(Vector3 p)
        {
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if (_dropCells.TryGetValue(Cell(p + new Vector3(dx * 4f, dy * 4f, 0)), out List<int>? list))
                        foreach (int i in list)
                            yield return i;
        }
    }

    /// <summary>
    /// A flow field over the mesh: walking distance from every polygon to the
    /// target and the next polygon toward it. A body steers at the furthest
    /// corner of the straight-line route along that corridor, and over a drop
    /// link when the route goes down one.
    /// </summary>
    private sealed class NavFlowField : FlowField
    {
        /// <summary>[guess] Feet this close to a corner of the route stand on it.</summary>
        private const float CornerReachedM = 0.25f;
        /// <summary>[guess] How far into the next polygon a body on a corner aims.</summary>
        private const float CrossIntoM = 0.4f;
        private readonly NavMap _nav;
        private readonly Graph _graph;
        private readonly float[] _distance;
        private readonly int[] _next;
        private readonly int _goal = -1;
        private readonly Vector3 _target;
        private readonly Func<Vector2, Vector3> _ground;
        private readonly NavOverlaySnapshot? _overlay;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public NavFlowField(NavMap nav, Graph graph, Vector3 target, Func<Vector2, Vector3> ground, NavOverlaySnapshot? overlay = null)
        {
            _nav = nav;
            _graph = graph;
            _ground = ground;
            _target = target;
            _overlay = overlay is { NeedsFilter: true } ? overlay : null;
            int n = graph.Refs.Length;
            _distance = new float[n];
            _next = new int[n];
            Array.Fill(_distance, float.PositiveInfinity);
            Array.Fill(_next, -1);
            IDtQueryFilter goalFilter = nav.FilterFor(_overlay);
            if (!nav.Floor(target, out long goalRef, out Vector3 floor, goalFilter, across: 2f, below: 3f, above: 1.5f) || !graph.Index.TryGetValue(goalRef, out _goal))
            {
                _goal = -1;
                return;
            }
            _target = floor;
            PriorityQueue<int, float> open = new();
            HashSet<long>? outside = _overlay?.Out?.Polygons;
            _distance[_goal] = Vector3.Distance(floor, graph.Centre[_goal]);
            open.Enqueue(_goal, _distance[_goal]);
            while (open.TryDequeue(out int u, out float du))
            {
                if (du > _distance[u])
                    continue;
                for (int k = graph.InStart[u]; k < graph.InStart[u + 1]; k++)
                {
                    int v = graph.InFrom[k];
                    if (outside is not null && outside.Contains(graph.Refs[v]))
                    {
                        // Out of the side's ground: a way back in from there, never a way through it.
                        if (_overlay!.PolyArea(graph.Refs[v]) != NavArea.Walkable || !_overlay.Traversal.Allows(graph.Area[v]))
                            continue;
                    }
                    else if (_overlay is not null && (outside is not null && outside.Contains(graph.Refs[u])
                        || _overlay.IsPolyBlocked(graph.Refs[v]) || !_overlay.Traversal.Allows(graph.Area[v])))
                        continue;
                    float dv = du + (_overlay is null || _overlay.Traversal.IsDefault ? graph.InCost[k]
                        : graph.InLength[k] * (_overlay.Traversal.Cost(graph.Area[v]) + _overlay.Traversal.Cost(graph.Area[u])) * 0.5f);
                    if (dv >= _distance[v])
                        continue;
                    _distance[v] = dv;
                    _next[v] = u;
                    open.Enqueue(v, dv);
                }
            }
        }

        public override Vector2 Target => new(_target.X, _target.Y);
        public override float TargetHeight => _target.Z;
        protected override Vector3 Ground(Vector2 p) => _ground(p);

        public override float DistanceFrom(Vector3 position)
        {
            if (_goal < 0 || !_nav.PolygonAt(position, out long r, out _) || !_graph.Index.TryGetValue(r, out int i))
                return float.PositiveInfinity;
            return _distance[i];
        }

        /// <summary>
        /// The corridor of polygons from the feet's to the target's along the
        /// field, pulled straight as <see cref="FindPath"/> pulls a searched
        /// one. Uses this thread's scratch.
        /// </summary>
        public override bool Route(Vector3 from, List<Vector3> corners)
        {
            corners.Clear();
            if (_goal < 0 || !_nav.PolygonAt(from, out long r, out Vector3 a) || !_graph.Index.TryGetValue(r, out int i) || float.IsInfinity(_distance[i]))
                return false;
            Scratch s = _nav._scratch.Value!;
            int count = 0;
            for (int at = i; ; at = _next[at])
            {
                if (at < 0 || count == s.Path.Length)
                    return false; // longer than a searched route may be
                s.Path[count++] = _graph.Refs[at];
                if (at == _goal)
                    break;
            }
            s.Query.FindStraightPath(ToRecast(a), ToRecast(_target), s.Path, count, s.Straight, out int n, s.Straight.Length, 0);
            for (int k = 1; k < n; k++)
                corners.Add(FromRecast(s.Straight[k].pos));
            if (corners.Count == 0)
                corners.Add(_target);
            _overlay?.KeepInside(a, corners);
            return true;
        }

        public override Vector2 SteerPoint(Vector3 position, int lookahead = 10)
        {
            Vector2 here = new(position.X, position.Y);
            if (_goal < 0 || !_nav.PolygonAt(position, out long r, out Vector3 floor) || !_graph.Index.TryGetValue(r, out int i))
                return here;
            if (float.IsInfinity(_distance[i]))
            {
                if (_overlay is not null && _overlay.IsPolyBlocked(r))
                {
                    int bestOut = -1;
                    float bestDist = float.PositiveInfinity;
                    for (int k = _graph.OutStart[i]; k < _graph.OutStart[i + 1]; k++)
                    {
                        int v = _graph.OutTo[k];
                        if (float.IsFinite(_distance[v]) && _distance[v] < bestDist)
                        {
                            bestDist = _distance[v];
                            bestOut = v;
                        }
                    }
                    if (bestOut >= 0)
                        return new Vector2(_graph.Centre[bestOut].X, _graph.Centre[bestOut].Y);
                }
                return here;
            }
            if (i == _goal)
                return Target;
            Scratch s = _nav._scratch.Value!;
            int count = 0, last = i;
            for (int at = i; at >= 0 && count < 48; at = _next[at])
            {
                s.Path[count++] = _graph.Refs[at];
                last = at;
                if (at == _goal)
                    break;
            }
            Vector3 end = last == _goal ? _target : _graph.Centre[last];
            s.Query.FindStraightPath(ToRecast(floor), ToRecast(end), s.Path, count, s.Straight, out int corners, 8, 0);
            if (corners < 2)
                return new Vector2(end.X, end.Y);
            // A corner the feet are already on is not the way on: a body that
            // walked onto a wall's corner was handed that same corner back and
            // stood on it, or, past it by a hand's width, was sent along the
            // wall and slid back (on one level 14% of walkers past one walled
            // square, where two floors overlap at a short edge). From a
            // corner, step across into the corridor's next polygon: every
            // crossing is a step nearer the target.
            DtStraightPath first = s.Straight[1];
            if (count > 1 && (first.flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) == 0
                && _nav.Mesh.GetTileAndPolyByRef(s.Path[1], out _, out DtPoly over).Succeeded() && over.GetPolyType() == DtPolyTypes.DT_POLYTYPE_GROUND
                && Vector2.DistanceSquared(here, new Vector2(first.pos.X, first.pos.Z)) < CornerReachedM * CornerReachedM
                && s.Query.ClosestPointOnPoly(s.Path[1], ToRecast(floor), out RcVec3f inside, out _).Succeeded())
            {
                Vector3 edge = FromRecast(inside), centre = _graph.Centre[_next[i]];
                Vector2 into = new(centre.X - edge.X, centre.Y - edge.Y);
                float length = into.Length();
                Vector2 across = new(edge.X, edge.Y);
                if (length > 1e-3f)
                    across += into / length * MathF.Min(CrossIntoM, length);
                return across;
            }
            Vector3 c = FromRecast(first.pos);
            // At the top of a drop the way on is its far end: step off.
            if ((first.flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0 && corners > 2
                && Vector2.DistanceSquared(here, new Vector2(c.X, c.Y)) < 0.75f * 0.75f)
                c = FromRecast(s.Straight[2].pos);
            Vector2 next = new(c.X, c.Y);
            if (_overlay?.Out is not { Area: { } area })
                return next;
            next = area.PullInside(next);
            return area.Leaves(here, next) && area.Round(here, next) is { Count: > 0 } by ? by[0] : next;
        }
    }
}
