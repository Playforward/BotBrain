using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace BotBrain.Maps;

/// <summary>
/// Routes for a vehicle on the walkers' navigation mesh (2026-11-30, V2
/// "simple driving"). The mesh is built for a person, so it reaches through
/// doorways, alleys and along drop links a vehicle cannot use. A vehicle's
/// route keeps off drop links and through openings wide enough for its hull:
/// a way from one polygon into the next is refused when the floor at the
/// middle of the shared edge is nearer a wall than the hull's half width
/// (less the margin the mesh was already cut back by). Each opening is
/// judged once and remembered, per width.
/// </summary>
public sealed partial class NavMap
{
    /// <summary>A route filter for a hull of one half width: no drop links, no narrow openings.</summary>
    private sealed class VehicleFilter(NavMap map, float clearance) : IDtQueryFilter
    {
        private readonly ConcurrentDictionary<(long, long), bool> _narrow = new();
        /// <summary>Polygons a vehicle of this width got stuck going into (<see cref="MarkVehicleStuck"/>).</summary>
        public readonly ConcurrentDictionary<long, byte> Stuck = new();
        /// <summary>How many are in <see cref="Stuck"/> (its own count takes every lock).</summary>
        public volatile int StuckCount;
        private readonly ThreadLocal<DtNavMeshQuery> _probe = new(() => new DtNavMeshQuery(map.Mesh));

        public bool PassFilter(long polyRef, DtMeshTile tile, DtPoly poly) =>
            (poly.flags & Walkable) != 0 && poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_GROUND;

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly,
            long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
        {
            float cost = RcVec3f.Distance(pa, pb);
            if (nextRef == 0 || curTile is null || curPoly is null)
                return cost;
            // Through a gap too narrow for the hull: worth a long way round [guess: 150 m]. Not closed:
            // a vehicle parked in a tight spot must still get out, and a huge cost makes the search
            // flood the whole level before it pays it.
            if (StuckCount > 0 && (Stuck.ContainsKey(nextRef) || Stuck.ContainsKey(curRef)))
                cost += NarrowCost;
            // Steep floor: stairs (Recast lays a flight as one slope), a bank no vehicle climbs.
            if (nextTile is not null && nextPoly is not null && Steep(nextRef, nextTile, nextPoly))
                cost += NarrowCost;
            return Narrow(curRef, curTile, curPoly, nextRef) ? cost + NarrowCost : cost;
        }

        public bool Narrow(long from, DtMeshTile tile, DtPoly poly, long to)
        {
            if (_narrow.TryGetValue((from, to), out bool narrow))
                return narrow;
            narrow = Measure(from, tile, poly, to);
            _narrow.TryAdd((from, to), narrow);
            return narrow;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private bool Measure(long from, DtMeshTile tile, DtPoly poly, long to)
        {
            for (int link = poly.firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
            {
                if (tile.links[link].refs != to)
                    continue;
                int k = tile.links[link].edge;
                if (k >= poly.vertCount)
                    return false;
                RcVec3f a = Vert(tile, poly, k), b = Vert(tile, poly, (k + 1) % poly.vertCount);
                // A link along part of a tile's border edge covers only that part.
                if (tile.links[link].side != 0xff)
                {
                    float lo = tile.links[link].bmin / 255f, hi = tile.links[link].bmax / 255f;
                    (a, b) = (RcVec3f.Lerp(a, b, lo), RcVec3f.Lerp(a, b, hi));
                }
                // A long opening is wide enough; only a short one (a doorway, an alley across) is measured.
                if (RcVec3f.Distance(a, b) > 2 * clearance + 1f)
                    return false;
                RcVec3f middle = RcVec3f.Lerp(a, b, 0.5f);
                if (!_probe.Value!.FindDistanceToWall(from, middle, clearance, this, out float hit, out _, out _).Succeeded())
                    return false;
                return hit < clearance;
            }
            return false;
        }

        private readonly ConcurrentDictionary<long, bool> _steep = new();

        /// <summary>A polygon steeper than <see cref="SteepDeg"/>, by the normal of its corners (Newell's method).</summary>
        public bool Steep(long polyRef, DtMeshTile tile, DtPoly poly)
        {
            if (_steep.TryGetValue(polyRef, out bool steep))
                return steep;
            float nx = 0, ny = 0, nz = 0;
            for (int k = 0; k < poly.vertCount; k++)
            {
                RcVec3f a = Vert(tile, poly, k), b = Vert(tile, poly, (k + 1) % poly.vertCount);
                nx += (a.Y - b.Y) * (a.Z + b.Z);
                ny += (a.Z - b.Z) * (a.X + b.X);
                nz += (a.X - b.X) * (a.Y + b.Y);
            }
            float length = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            steep = length > 1e-6f && MathF.Abs(ny) / length < MathF.Cos(SteepDeg * MathF.PI / 180f); // Recast's y is up
            _steep.TryAdd(polyRef, steep);
            return steep;
        }

        private static RcVec3f Vert(DtMeshTile tile, DtPoly poly, int k) =>
            new(tile.data.verts[poly.verts[k] * 3], tile.data.verts[poly.verts[k] * 3 + 1], tile.data.verts[poly.verts[k] * 3 + 2]);
    }

    /// <summary>Per-world runtime vehicle filter applying a <see cref="NavOverlaySnapshot"/> with hull padding.</summary>
    private sealed class OverlayVehicleFilter(NavMap map, VehicleFilter inner, NavOverlaySnapshot overlay, float extraPad, long allowStartPoly) : IDtQueryFilter
    {
        public bool PassFilter(long polyRef, DtMeshTile tile, DtPoly poly)
        {
            if (!inner.PassFilter(polyRef, tile, poly))
                return false;
            if (polyRef == allowStartPoly)
                return true;
            if (overlay.IsPolyBlocked(polyRef, allowBreachable: false))
                return false;
            if (extraPad > 0f && tile is not null && poly is not null)
            {
                float pad = map.BuiltFor.Radius + extraPad;
                for (int i = 0; i < overlay.ActiveVolumes.Count; i++)
                    if (overlay.ActiveVolumes[i].OverlapsPolygon(tile, poly, pad))
                        return false;
            }
            return true;
        }

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly,
            long nextRef, DtMeshTile nextTile, DtPoly nextPoly) =>
            inner.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);
    }

    private readonly ConcurrentDictionary<int, VehicleFilter> _vehicleFilters = new();

    /// <summary>What a vehicle route pays to go through an opening narrower than the hull, metres.</summary>
    private const float NarrowCost = 150f;

    /// <summary>Floor steeper than this costs a vehicle route as much as a narrow opening, degrees [guess: the owner's APC climbed at most about 12° on Valor (p90)].</summary>
    private const float SteepDeg = 22f;

    /// <summary>The most polygons one vehicle route search looks at.</summary>
    private const int RouteBudget = 6000;

    private VehicleFilter VehicleFilterFor(float halfWidth)
    {
        // The mesh is already cut back by the walker's radius; the rest of the half width, plus a little [guess: 0.3 m].
        float clearance = MathF.Max(0.3f, halfWidth - BuiltFor.Radius + 0.3f);
        int key = (int)MathF.Round(clearance * 10);
        return _vehicleFilters.GetOrAdd(key, _ => new VehicleFilter(this, key / 10f));
    }

    /// <summary>
    /// A route for a vehicle of the given half width, as points to steer
    /// through (the first is the next to head for); false if there is none.
    /// The corners of the shortest route hug walls, so the line is walked
    /// every couple of metres and each point nearer a wall than the hull
    /// needs is moved out along the wall's normal where the floor allows
    /// [guess: 2 m spacing]. Route to open ground: a target behind a narrow
    /// opening makes the search cover the whole mesh before it pays to go
    /// through.
    /// </summary>
    public bool VehicleRoute(Vector3 from, Vector3 to, float halfWidth, List<Vector3> corners) =>
        VehicleRoute(from, to, halfWidth, corners, CancellationToken.None, null);

    public bool VehicleRoute(Vector3 from, Vector3 to, float halfWidth, List<Vector3> corners, CancellationToken ct) =>
        VehicleRoute(from, to, halfWidth, corners, ct, null);

    public bool VehicleRoute(Vector3 from, Vector3 to, float halfWidth, List<Vector3> corners, CancellationToken ct, NavOverlaySnapshot? overlay)
    {
        corners.Clear();
        if (ct.IsCancellationRequested)
            return false;
        VehicleFilter baseFilter = VehicleFilterFor(halfWidth);
        if (!Floor(from, out long start, out Vector3 a, _filter, across: 3f, below: 2f, above: 2f))
            return false;
        float extraPad = MathF.Max(0f, halfWidth - BuiltFor.Radius);
        IDtQueryFilter filter = overlay is { IsEmpty: false }
            ? new OverlayVehicleFilter(this, baseFilter, overlay, extraPad, start)
            : baseFilter;
        if (!Floor(to, out long end, out Vector3 b, filter, across: 4f, below: 3f, above: 2f))
            return false;
        Scratch s = _scratch.Value!;
        // A bounded search: a target only reached through a costly opening makes an open search cover
        // the whole level (300 ms on Sver); past the budget it takes the best part-way route [guess: 6000].
        s.Query.InitSlicedFindPath(start, end, ToRecast(a), ToRecast(b), filter, 0);
        for (int done = 0; done < RouteBudget; done += 512)
        {
            if (ct.IsCancellationRequested)
                return false;
            var status = s.Query.UpdateSlicedFindPath(Math.Min(512, RouteBudget - done), out _);
            if (!status.InProgress())
                break;
        }
        if (ct.IsCancellationRequested)
            return false;
        s.Query.FinalizeSlicedFindPath(s.Path, out int count, s.Path.Length);
        if (count == 0)
            return false;
        if (s.Path[count - 1] != end)
        {
            // Part of the way: to the nearest point of the last polygon reached.
            if (!s.Query.ClosestPointOnPoly(s.Path[count - 1], ToRecast(b), out RcVec3f near, out _).Succeeded())
                return false;
            b = FromRecast(near);
            if (Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y)) < 10f)
                return false;
        }
        s.Query.FindStraightPath(ToRecast(a), ToRecast(b), s.Path, count, s.Straight, out int n, s.Straight.Length, 0);
        float need = halfWidth - BuiltFor.Radius + 1f; // [guess: a metre spare; pursuit cuts the corners it turns round]
        Vector3 previous = a;
        for (int i = 1; i < n; i++)
        {
            if (ct.IsCancellationRequested)
                return false;
            Vector3 corner = FromRecast(s.Straight[i].pos);
            float length = Vector3.Distance(previous, corner);
            int steps = Math.Max(1, (int)(length / 2f));
            for (int k = 1; k <= steps; k++)
            {
                Vector3 point = Vector3.Lerp(previous, corner, k / (float)steps);
                corners.Add(AwayFromWalls(point, need, overlay));
            }
            previous = corner;
        }
        if (corners.Count == 0)
            corners.Add(b);
        return true;
    }

    /// <summary>A point moved out from the nearest wall until it is <paramref name="need"/> metres clear, where the floor goes that far; else as far as it goes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Vector3 AwayFromWalls(Vector3 point, float need, NavOverlaySnapshot? overlay)
    {
        IDtQueryFilter filter = overlay is { IsEmpty: false } ? new OverlayFilter(overlay) : _filter;
        if (!Floor(point, out long polygon, out Vector3 floor, filter, across: 1f, below: 1.5f, above: 1.5f))
            return point;
        Scratch s = _scratch.Value!;
        if (!s.Query.FindDistanceToWall(polygon, ToRecast(floor), need, filter, out float hit, out _, out RcVec3f normal).Succeeded() || hit >= need)
            return point;
        Vector2 away = new(normal.X, normal.Z);
        if (away.LengthSquared() < 1e-6f)
            return point;
        away = Vector2.Normalize(away);
        for (float push = need - hit + 0.2f; push > 0.15f; push *= 0.5f)
        {
            Vector3 moved = new(floor.X + away.X * push, floor.Y + away.Y * push, floor.Z);
            if (StraightWalk(floor, moved, overlay))
                return moved;
        }
        return point;
    }

    /// <summary>How far the floor at a point runs before a wall or an edge, up to <paramref name="most"/> metres (0 off the floor). The mesh is already cut back by a walker's radius.</summary>
    public float Clearance(Vector3 point, float most)
    {
        if (!Floor(point, out long polygon, out Vector3 floor, across: 1f, below: 1.5f, above: 1.5f))
            return 0;
        Scratch s = _scratch.Value!;
        return s.Query.FindDistanceToWall(polygon, ToRecast(floor), most, _filter, out float hit, out _, out _).Succeeded() ? MathF.Min(hit, most) : 0;
    }

    /// <summary>
    /// A vehicle of this half width got stuck with its nose at a point (a gap
    /// between two posts the opening check took for wide, a kerb): the floor
    /// within <paramref name="radius"/> of it costs as much as a narrow
    /// opening to every later route for that width. The level's own memory of
    /// where vehicles do not fit, kept for as long as the map is loaded.
    /// </summary>
    public void MarkVehicleStuck(Vector3 at, float halfWidth, float radius = 2f)
    {
        VehicleFilter filter = VehicleFilterFor(halfWidth);
        Scratch s = _scratch.Value!;
        s.Query.QueryPolygons(ToRecast(at), new RcVec3f(radius, 2f, radius), _filter, s.Near, out int count, s.Near.Length);
        for (int i = 0; i < count; i++)
            if (filter.Stuck.TryAdd(s.Near[i], 0))
                filter.StuckCount++;
    }

    /// <summary>Whether a vehicle of this half width could pass from one polygon into the next (for tests and tools).</summary>
    public bool VehicleCanPass(long from, long to, float halfWidth)
    {
        if (!Mesh.GetTileAndPolyByRef(from, out DtMeshTile tile, out DtPoly poly).Succeeded())
            return false;
        return !VehicleFilterFor(halfWidth).Narrow(from, tile, poly, to);
    }
}
