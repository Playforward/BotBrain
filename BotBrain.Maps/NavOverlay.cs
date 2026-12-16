using System.Numerics;
using System.Runtime.CompilerServices;
using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace BotBrain.Maps;

/// <summary>Runtime per-world polygon/cell area overrides.</summary>
public static class NavArea
{
    public const byte Walkable = 0;
    public const byte Blocked = 1;
    public const byte Breachable = 2;
}

/// <summary>Game-agnostic static toggleable barrier geometry registered on a world's <see cref="NavOverlay"/>.</summary>
public readonly record struct BarrierDefinition(
    int Id,
    Vector3 Center,
    Vector3 HalfExtents,
    float Yaw,
    bool InitiallyBlocked,
    int? ObjectiveId);

/// <summary>Game-agnostic transient dynamic obstacle cylinder (e.g. a parked or wrecked vehicle hull).</summary>
public readonly record struct ObstacleDefinition(
    uint Id,
    Vector3 Center,
    float RadiusM,
    float HeightM);

/// <summary>An active blocking volume in a <see cref="NavOverlaySnapshot"/>.</summary>
public readonly record struct BlockedVolume(
    bool IsCylinder,
    Vector3 Center,
    Vector3 HalfExtents,
    float Yaw,
    float CosYaw,
    float SinYaw,
    float RadiusM,
    float HeightM,
    int? ObjectiveId)
{
    public static BlockedVolume Box(Vector3 center, Vector3 halfExtents, float yaw, int? objectiveId) =>
        new(false, center, halfExtents, yaw, MathF.Cos(yaw), MathF.Sin(yaw), 0f, 0f, objectiveId);

    public static BlockedVolume Cylinder(Vector3 center, float radiusM, float heightM) =>
        new(true, center, default, 0f, 1f, 0f, radiusM, heightM, null);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool ContainsPoint(Vector3 p, float padRadius = 0f)
    {
        if (IsCylinder)
        {
            if (p.Z < Center.Z - 0.5f || p.Z > Center.Z + HeightM)
                return false;
            float r = RadiusM + padRadius;
            float dx = p.X - Center.X, dy = p.Y - Center.Y;
            return dx * dx + dy * dy <= r * r;
        }
        if (p.Z < Center.Z - HalfExtents.Z - 0.5f || p.Z > Center.Z + HalfExtents.Z + 0.5f)
            return false;
        float vx = p.X - Center.X, vy = p.Y - Center.Y;
        float lx = vx * CosYaw + vy * SinYaw;
        float ly = -vx * SinYaw + vy * CosYaw;
        return MathF.Abs(lx) <= HalfExtents.X + padRadius && MathF.Abs(ly) <= HalfExtents.Y + padRadius;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool IntersectsSegment(Vector3 a, Vector3 b, float padRadius = 0f)
    {
        if (IsCylinder)
        {
            float minZ = MathF.Min(a.Z, b.Z), maxZ = MathF.Max(a.Z, b.Z);
            if (maxZ < Center.Z - 0.5f || minZ > Center.Z + HeightM)
                return false;
            float r = RadiusM + padRadius;
            return DistSqPointToSegment2D(new Vector2(Center.X, Center.Y), new Vector2(a.X, a.Y), new Vector2(b.X, b.Y)) <= r * r;
        }

        // Z slab
        float zMin = Center.Z - HalfExtents.Z - 0.5f;
        float zMax = Center.Z + HalfExtents.Z + 0.5f;
        float tMin = 0f, tMax = 1f;
        if (!ClipSlab(a.Z, b.Z - a.Z, zMin, zMax, ref tMin, ref tMax))
            return false;

        // Transform XY into local OBB coordinates
        float ax = a.X - Center.X, ay = a.Y - Center.Y;
        float bx = b.X - Center.X, by = b.Y - Center.Y;
        float lax = ax * CosYaw + ay * SinYaw;
        float lay = -ax * SinYaw + ay * CosYaw;
        float lbx = bx * CosYaw + by * SinYaw;
        float lby = -bx * SinYaw + by * CosYaw;

        float hx = HalfExtents.X + padRadius;
        float hy = HalfExtents.Y + padRadius;
        if (!ClipSlab(lax, lbx - lax, -hx, hx, ref tMin, ref tMax))
            return false;
        return ClipSlab(lay, lby - lay, -hy, hy, ref tMin, ref tMax);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool OverlapsPolygon(DtMeshTile tile, DtPoly poly, float padRadius)
    {
        if (poly.vertCount == 0)
            return false;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        Span<Vector2> pts = stackalloc Vector2[Math.Min(poly.vertCount, 8)];
        int count = Math.Min(poly.vertCount, 8);
        for (int i = 0; i < count; i++)
        {
            int vi = poly.verts[i] * 3;
            float x = tile.data.verts[vi];
            float z = tile.data.verts[vi + 1];
            float y = tile.data.verts[vi + 2];
            pts[i] = new Vector2(x, y);
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }
        if (IsCylinder)
        {
            if (maxZ < Center.Z - 0.5f || minZ > Center.Z + HeightM)
                return false;
            return PolygonIntersectsCircle2D(pts[..count], new Vector2(Center.X, Center.Y), RadiusM + padRadius);
        }
        if (maxZ < Center.Z - HalfExtents.Z - 0.5f || minZ > Center.Z + HalfExtents.Z + 0.5f)
            return false;
        return PolygonIntersectsObb2D(pts[..count], new Vector2(Center.X, Center.Y), HalfExtents.X + padRadius, HalfExtents.Y + padRadius, CosYaw, SinYaw);
    }

    private static bool ClipSlab(float p0, float d, float min, float max, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(d) < 1e-6f)
            return p0 >= min && p0 <= max;
        float inv = 1f / d;
        float t1 = (min - p0) * inv;
        float t2 = (max - p0) * inv;
        if (t1 > t2) (t1, t2) = (t2, t1);
        tMin = MathF.Max(tMin, t1);
        tMax = MathF.Min(tMax, t2);
        return tMin <= tMax;
    }

    private static float DistSqPointToSegment2D(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-8f)
            return Vector2.DistanceSquared(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector2.DistanceSquared(p, a + ab * t);
    }

    internal static bool PolygonIntersectsCircle2D(ReadOnlySpan<Vector2> poly, Vector2 c, float radius)
    {
        if (PointInConvexPolygon2D(c, poly))
            return true;
        float rSq = radius * radius;
        for (int i = 0; i < poly.Length; i++)
        {
            Vector2 a = poly[i], b = poly[(i + 1) % poly.Length];
            if (DistSqPointToSegment2D(c, a, b) <= rSq)
                return true;
        }
        return false;
    }

    private static bool PointInConvexPolygon2D(Vector2 p, ReadOnlySpan<Vector2> poly)
    {
        bool pos = false, neg = false;
        for (int i = 0; i < poly.Length; i++)
        {
            Vector2 a = poly[i], b = poly[(i + 1) % poly.Length];
            float cross = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            if (cross > 1e-5f) pos = true;
            else if (cross < -1e-5f) neg = true;
            if (pos && neg)
                return false;
        }
        return true;
    }

    internal static bool PolygonIntersectsObb2D(ReadOnlySpan<Vector2> poly, Vector2 center, float hx, float hy, float cosYaw, float sinYaw)
    {
        Span<Vector2> bufA = stackalloc Vector2[16];
        Span<Vector2> bufB = stackalloc Vector2[16];
        int count = Math.Min(poly.Length, 16);
        for (int i = 0; i < count; i++)
        {
            float vx = poly[i].X - center.X, vy = poly[i].Y - center.Y;
            bufA[i] = new Vector2(vx * cosYaw + vy * sinYaw, -vx * sinYaw + vy * cosYaw);
        }
        count = ClipHalfPlane(bufA[..count], bufB, 0, -hx, +1); if (count == 0) return false;
        count = ClipHalfPlane(bufB[..count], bufA, 0, +hx, -1); if (count == 0) return false;
        count = ClipHalfPlane(bufA[..count], bufB, 1, -hy, +1); if (count == 0) return false;
        count = ClipHalfPlane(bufB[..count], bufA, 1, +hy, -1);
        return count > 0;
    }

    private static int ClipHalfPlane(ReadOnlySpan<Vector2> input, Span<Vector2> output, int axis, float bound, int sign)
    {
        int outCount = 0;
        if (input.Length == 0)
            return 0;
        Vector2 prev = input[^1];
        float prevD = ((axis == 0 ? prev.X : prev.Y) - bound) * sign;
        for (int i = 0; i < input.Length; i++)
        {
            Vector2 curr = input[i];
            float currD = ((axis == 0 ? curr.X : curr.Y) - bound) * sign;
            if (currD >= 0)
            {
                if (prevD < 0 && outCount < output.Length)
                    output[outCount++] = Vector2.Lerp(prev, curr, prevD / (prevD - currD));
                if (outCount < output.Length)
                    output[outCount++] = curr;
            }
            else if (prevD >= 0 && outCount < output.Length)
            {
                output[outCount++] = Vector2.Lerp(prev, curr, prevD / (prevD - currD));
            }
            prev = curr;
            prevD = currD;
        }
        return outCount;
    }
}

/// <summary>What changed on a <see cref="NavOverlay.ApplyUpdate"/> call.</summary>
public sealed record NavOverlayChange(bool Changed, IReadOnlyList<BlockedVolume> NewlyBlocked, IReadOnlyList<BlockedVolume> NewlyOpened);

/// <summary>
/// Immutable snapshot of a world's runtime nav barrier and dynamic obstacle state.
/// Safe to pass to worker threads (<c>Task.Run</c> / <c>Parallel.For</c>) without locking.
/// </summary>
public sealed class NavOverlaySnapshot
{
    public static readonly NavOverlaySnapshot Empty = new(0, new Dictionary<long, byte>(), new Dictionary<int, byte>(), new Dictionary<long, int>(), [], NavTraversal.Default);

    public int Version { get; }
    public IReadOnlyDictionary<long, byte> PolyAreas { get; }
    public IReadOnlyDictionary<int, byte> CellAreas { get; }
    public IReadOnlyDictionary<long, int> BreachablePolyObjectives { get; }
    public IReadOnlyList<BlockedVolume> ActiveVolumes { get; }

    public bool IsEmpty => PolyAreas.Count == 0 && CellAreas.Count == 0 && ActiveVolumes.Count == 0;

    /// <summary>This world's area costs and gates for routes over the navigation mesh.</summary>
    public NavTraversal Traversal { get; }

    /// <summary>Whether a mesh query must use a filter of this snapshot's (something blocked, or costs and gates not the map's own).</summary>
    public bool NeedsFilter { get; }

    internal NavOverlaySnapshot(
        int version,
        Dictionary<long, byte> polyAreas,
        Dictionary<int, byte> cellAreas,
        Dictionary<long, int> breachablePolyObjectives,
        List<BlockedVolume> activeVolumes,
        NavTraversal traversal)
    {
        Version = version;
        Traversal = traversal;
        PolyAreas = polyAreas;
        CellAreas = cellAreas;
        BreachablePolyObjectives = breachablePolyObjectives;
        ActiveVolumes = activeVolumes;
        NeedsFilter = !IsEmpty || !traversal.IsDefault;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte PolyArea(long polyRef) => PolyAreas.TryGetValue(polyRef, out byte area) ? area : NavArea.Walkable;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsPolyBlocked(long polyRef, bool allowBreachable = false)
    {
        if (!PolyAreas.TryGetValue(polyRef, out byte area))
            return false;
        return area == NavArea.Blocked || (area == NavArea.Breachable && !allowBreachable);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsCellBlocked(int cellIndex, bool allowBreachable = false)
    {
        if (!CellAreas.TryGetValue(cellIndex, out byte area))
            return false;
        return area == NavArea.Blocked || (area == NavArea.Breachable && !allowBreachable);
    }

    public bool PointBlocked(Vector3 p, float padRadius = 0f)
    {
        for (int i = 0; i < ActiveVolumes.Count; i++)
            if (ActiveVolumes[i].ContainsPoint(p, padRadius))
                return true;
        return false;
    }

    public bool SegmentIntersectsBlocked(Vector3 a, Vector3 b, float padRadius = 0f)
    {
        for (int i = 0; i < ActiveVolumes.Count; i++)
            if (ActiveVolumes[i].IntersectsSegment(a, b, padRadius))
                return true;
        return false;
    }

    public bool CorridorIntersects(IReadOnlyList<Vector3> path, int startIndex, Vector3 currentPos, IReadOnlyList<BlockedVolume> volumes, float padRadius = 0f)
    {
        if (volumes.Count == 0 || path.Count == 0)
            return false;
        int start = Math.Clamp(startIndex, 0, path.Count - 1);
        Vector3 prev = currentPos;
        for (int i = start; i < path.Count; i++)
        {
            Vector3 next = path[i];
            for (int v = 0; v < volumes.Count; v++)
                if (volumes[v].IntersectsSegment(prev, next, padRadius))
                    return true;
            prev = next;
        }
        return false;
    }
}

/// <summary>
/// Per-world runtime navigation overlay on top of a shared immutable <see cref="GridMap"/> / <see cref="NavMap"/>.
/// Tracks static toggleable barriers and transient dynamic obstacles, publishing lock-free <see cref="NavOverlaySnapshot"/>s.
/// </summary>
public sealed class NavOverlay
{
    private sealed class BarrierEntry(BarrierDefinition def, long[] polys, int[] cells)
    {
        public readonly BarrierDefinition Def = def;
        public readonly BlockedVolume Volume = BlockedVolume.Box(def.Center, def.HalfExtents, def.Yaw, def.ObjectiveId);
        public readonly long[] Polygons = polys;
        public readonly int[] Cells = cells;
        public bool Blocked = def.InitiallyBlocked;
    }

    private sealed class ObstacleEntry(ObstacleDefinition def, long[] polys, int[] cells)
    {
        public readonly ObstacleDefinition Def = def;
        public readonly BlockedVolume Volume = BlockedVolume.Cylinder(def.Center, def.RadiusM, def.HeightM);
        public readonly long[] Polygons = polys;
        public readonly int[] Cells = cells;
    }

    private readonly GridMap _map;
    private readonly Dictionary<int, BarrierEntry> _barriers = [];
    private List<ObstacleEntry> _obstacles = [];
    private int _version;
    private volatile NavOverlaySnapshot _snapshot = NavOverlaySnapshot.Empty;

    public NavOverlay(GridMap map) => _map = map;

    public NavOverlaySnapshot Snapshot => _snapshot;

    public void RegisterBarriers(IEnumerable<BarrierDefinition> barriers)
    {
        foreach (BarrierDefinition def in barriers)
        {
            long[] polys = _map.Nav?.PolygonsInObb(def.Center, def.HalfExtents, def.Yaw) ?? [];
            int[] cells = _map.CellsInObb(def.Center, def.HalfExtents, def.Yaw);
            _barriers[def.Id] = new BarrierEntry(def, polys, cells);
        }
        RebuildSnapshot();
    }

    public NavOverlayChange ApplyUpdate(IReadOnlyDictionary<int, bool>? states, IReadOnlyList<ObstacleDefinition>? obstacles)
    {
        bool changed = false;
        List<BlockedVolume> newlyBlocked = [];
        List<BlockedVolume> newlyOpened = [];

        if (states is not null)
        {
            foreach ((int id, bool blocked) in states)
            {
                if (!_barriers.TryGetValue(id, out BarrierEntry? entry) || entry.Blocked == blocked)
                    continue;
                entry.Blocked = blocked;
                changed = true;
                if (blocked)
                    newlyBlocked.Add(entry.Volume);
                else
                    newlyOpened.Add(entry.Volume);
            }
        }

        if (obstacles is not null)
        {
            List<ObstacleEntry> next = new(obstacles.Count);
            Dictionary<uint, ObstacleEntry> prevById = [];
            foreach (ObstacleEntry old in _obstacles)
                prevById[old.Def.Id] = old;

            HashSet<uint> seen = [];
            foreach (ObstacleDefinition def in obstacles)
            {
                seen.Add(def.Id);
                if (prevById.TryGetValue(def.Id, out ObstacleEntry? existing)
                    && Vector3.DistanceSquared(existing.Def.Center, def.Center) < 0.09f
                    && MathF.Abs(existing.Def.RadiusM - def.RadiusM) < 0.05f
                    && MathF.Abs(existing.Def.HeightM - def.HeightM) < 0.05f)
                {
                    next.Add(existing);
                }
                else
                {
                    changed = true;
                    long[] polys = _map.Nav?.PolygonsInCylinder(def.Center, def.RadiusM, def.HeightM) ?? [];
                    int[] cells = _map.CellsInCylinder(def.Center, def.RadiusM);
                    ObstacleEntry created = new(def, polys, cells);
                    next.Add(created);
                    newlyBlocked.Add(created.Volume);
                    if (existing is not null)
                        newlyOpened.Add(existing.Volume);
                }
            }
            foreach (ObstacleEntry old in _obstacles)
            {
                if (!seen.Contains(old.Def.Id))
                {
                    changed = true;
                    newlyOpened.Add(old.Volume);
                }
            }
            _obstacles = next;
        }

        if (!changed)
            return new NavOverlayChange(false, newlyBlocked, newlyOpened);

        RebuildSnapshot();
        return new NavOverlayChange(true, newlyBlocked, newlyOpened);
    }

    private void RebuildSnapshot()
    {
        Dictionary<long, byte> polyAreas = [];
        Dictionary<int, byte> cellAreas = [];
        Dictionary<long, int> breachablePolyObjectives = [];
        List<BlockedVolume> activeVolumes = [];

        foreach (BarrierEntry entry in _barriers.Values)
        {
            if (!entry.Blocked)
                continue;
            activeVolumes.Add(entry.Volume);
            byte area = entry.Def.ObjectiveId.HasValue ? NavArea.Breachable : NavArea.Blocked;
            foreach (long p in entry.Polygons)
            {
                if (area == NavArea.Blocked)
                {
                    polyAreas[p] = NavArea.Blocked;
                    breachablePolyObjectives.Remove(p);
                }
                else if (!polyAreas.ContainsKey(p))
                {
                    polyAreas[p] = NavArea.Breachable;
                    breachablePolyObjectives[p] = entry.Def.ObjectiveId!.Value;
                }
            }
            foreach (int c in entry.Cells)
            {
                if (area == NavArea.Blocked || !cellAreas.ContainsKey(c))
                    cellAreas[c] = area;
            }
        }

        foreach (ObstacleEntry obs in _obstacles)
        {
            activeVolumes.Add(obs.Volume);
            foreach (long p in obs.Polygons)
            {
                polyAreas[p] = NavArea.Blocked;
                breachablePolyObjectives.Remove(p);
            }
            foreach (int c in obs.Cells)
                cellAreas[c] = NavArea.Blocked;
        }

        _snapshot = new NavOverlaySnapshot(++_version, polyAreas, cellAreas, breachablePolyObjectives, activeVolumes, _traversal);
    }

    private NavTraversal _traversal = NavTraversal.Default;

    /// <summary>
    /// This world's area costs and gates (no vaults for a game
    /// without the action, ladders off, swimming dearer). Published with the next
    /// snapshot, at once.
    /// </summary>
    public void SetTraversal(NavTraversal traversal)
    {
        _traversal = traversal;
        RebuildSnapshot();
    }
}
