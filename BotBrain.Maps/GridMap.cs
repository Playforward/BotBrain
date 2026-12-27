using System.Runtime.CompilerServices;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace BotBrain.Maps;

public enum MapPointKind : byte
{
    Spawn = 1,
    Zone = 2,
    Interest = 3,
    /// <summary>A spot with a long view over the routes and, usually, something at its back: where a camper waits.</summary>
    Vantage = 4,
}

/// <param name="Height">The floor's height at the point (package version 4 on); NaN where only the grid's ground is known.</param>
public readonly record struct MapPoint(MapPointKind Kind, byte Team, int Id, Vector2 Position, float Radius, float Height = float.NaN);

/// <summary>
/// The simplest map package: a flat grid of free and blocked cells with
/// annotated points. It answers the three questions the brain and the body
/// kit ask of any map: can A see B, how do I get from A to B, and where does
/// a ray stop. A navigation-mesh package answers the same questions for real
/// levels (spec section 9).
/// Not thread-safe: path queries share scratch buffers.
/// </summary>
public sealed class GridMap
{
    public const float AgentRadius = 0.35f;
    private const uint Magic = 0x4D474242; // "BBGM"

    private static readonly int[] Dx = [1, -1, 0, 0, 1, 1, -1, -1];
    private static readonly int[] Dy = [0, 0, 1, -1, 1, -1, 1, -1];
    private static readonly int[] Opposite = [1, 0, 3, 2, 7, 6, 5, 4];

    private readonly byte[] _blocked;
    private readonly List<MapPoint> _points;
    private readonly float[]? _ground;
    private readonly byte[]? _links;

    /// <summary>
    /// The 2D route search's buffers, one set per thread (2026-12-03): the
    /// brain builds objective routes on every core at match start, and a
    /// driver's route is searched on a worker while the tick runs, so a
    /// shared set would let two searches overwrite each other.
    /// </summary>
    private sealed class Search
    {
        public int[]? G, Stamp, Parent;
        public int Generation;
        public readonly PriorityQueue<int, int> Open = new();
        public readonly List<int> Cells = [];
    }

    private readonly ThreadLocal<Search> _search = new(() => new Search());

    public string Id { get; }
    public int Width { get; }
    public int Height { get; }
    public float CellSize { get; }

    /// <summary>World position of the corner of cell (0, 0).</summary>
    public Vector2 Origin { get; }

    /// <summary>The level's collision, for sight lines and shots in three dimensions. Null for a flat map.</summary>
    public TriangleMesh? Mesh { get; }

    /// <summary>The navigation mesh: every floor, upstairs included (package version 3). Null in older packages.</summary>
    public NavMap? Nav { get; }

    /// <summary>Soft concealment volumes (grass, brush, canopies; package version 5). Null when absent.</summary>
    public ConcealmentMap? Concealment { get; }

    /// <summary>Toggleable barrier geometries (gates, fortifications, bridges; package version 6). Null when absent.</summary>
    public BarrierGeometryMap? Barriers { get; }

    /// <summary>Where the game's special moves lead: jumps, hooks, gliders (package version 7). Null when absent.</summary>
    public MoveLinkMap? Moves { get; }

    /// <summary>Whether cells carry a ground height and say which neighbours can be walked to.</summary>
    public bool HasGround => _ground is not null;

    /// <summary>
    /// How much room a body is given against blocked cells. On a map built
    /// from a level the cells themselves were only marked walkable where a
    /// body has room, so almost none is needed on top; on a flat map the
    /// cells are the walls and the body needs its whole radius.
    /// </summary>
    public float BodyRadius => HasGround ? 0.1f : AgentRadius;

    public IReadOnlyList<MapPoint> Points => _points;
    public float WorldWidth => Width * CellSize;
    public float WorldHeight => Height * CellSize;

    /// <summary>Rays cast since creation, for cost accounting.</summary>
    public long RaysCast;

    /// <param name="ground">Height of the walkable surface in each cell, or null for a flat map at height 0.</param>
    /// <param name="links">
    /// Per cell, a bit for each of the eight neighbours that can be walked to
    /// (bit order: +x, -x, +y, -y, then the diagonals +x+y, +x-y, -x+y, -x-y).
    /// Null means any two free neighbours connect. Needed where free cells
    /// are separated by a ledge or a wall thinner than a cell.
    /// </param>
    public GridMap(string id, int width, int height, float cellSize, byte[] blocked, List<MapPoint> points,
        Vector2 origin = default, float[]? ground = null, byte[]? links = null, TriangleMesh? mesh = null, NavMap? nav = null, ConcealmentMap? concealment = null,
        BarrierGeometryMap? barriers = null, MoveLinkMap? moves = null)
    {
        if (blocked.Length != width * height || (ground is not null && ground.Length != blocked.Length)
            || (links is not null && links.Length != blocked.Length))
            throw new ArgumentException("cell arrays do not match the map size");
        Id = id;
        Width = width;
        Height = height;
        CellSize = cellSize;
        Origin = origin;
        Mesh = mesh;
        Nav = nav;
        Concealment = concealment;
        Barriers = barriers;
        Moves = moves;
        _blocked = blocked;
        _points = points;
        _ground = ground;
        _links = links;
    }

    private readonly object _pocketGate = new();
    private bool[]? _pocket;
    private volatile bool _pocketDone;

    /// <summary>
    /// Whether a point lies in a one-way pocket: floor the main walkable
    /// ground leads into (a drop off a ledge) but has no walkable way back
    /// out of. Routes never enter one (nothing in a pocket reaches anywhere
    /// else); a body can still fall in by stepping off the route. Worked out
    /// once from the cells' links, on the first call; false on a map without
    /// links (every step there walks both ways) and on a navigation mesh.
    /// 2026-12-14: one large level has 117 such pockets, 1,018 cells.
    /// </summary>
    public bool InOneWayPocket(Vector2 p)
    {
        bool[]? pocket = Pockets();
        if (pocket is null)
            return false;
        int cx = CellX(p.X), cy = CellY(p.Y);
        return (uint)cx < (uint)Width && (uint)cy < (uint)Height && pocket[cy * Width + cx];
    }

    /// <summary>How many cells lie in one-way pockets (see <see cref="InOneWayPocket"/>).</summary>
    public int OneWayPocketCells => Pockets()?.Count(x => x) ?? 0;

    private bool[]? Pockets()
    {
        if (_pocketDone)
            return _pocket;
        lock (_pocketGate)
        {
            if (!_pocketDone)
            {
                _pocket = _links is null || Nav is not null ? null : FindPockets();
                _pocketDone = true;
            }
        }
        return _pocket;
    }

    /// <summary>
    /// The main ground is the largest set of cells that all walk to each
    /// other; a pocket cell is one the main ground walks to that cannot walk
    /// back. The main ground is found from the map's points, then a stride of
    /// free cells, taking the first set holding at least 40% of the floor.
    /// </summary>
    private bool[]? FindPockets()
    {
        int n = Width * Height, free = 0;
        for (int i = 0; i < n; i++)
            if (_blocked[i] == 0)
                free++;
        if (free == 0)
            return null;
        List<int> seeds = [];
        foreach (MapPoint point in _points)
        {
            int cx = CellX(point.Position.X), cy = CellY(point.Position.Y);
            if (!IsBlockedCell(cx, cy))
                seeds.Add(cy * Width + cx);
        }
        int stride = Math.Max(1, n / 16);
        for (int i = stride / 2; i < n; i += stride)
            if (_blocked[i] == 0)
                seeds.Add(i);
        bool[] forward = new bool[n], back = new bool[n];
        Queue<int> queue = new();
        foreach (int seed in seeds.Take(24))
        {
            Array.Clear(forward);
            Array.Clear(back);
            Walk(seed, forward, queue, reverse: false);
            Walk(seed, back, queue, reverse: true);
            int main = 0;
            for (int i = 0; i < n; i++)
                if (forward[i] && back[i])
                    main++;
            if (main < free * 0.4f)
                continue;
            bool[] pocket = new bool[n];
            for (int i = 0; i < n; i++)
                pocket[i] = forward[i] && !back[i];
            return pocket;
        }
        return null;
    }

    /// <summary>Breadth-first over the links, from a cell (or, reversed, to it).</summary>
    private void Walk(int start, bool[] seen, Queue<int> queue, bool reverse)
    {
        queue.Clear();
        seen[start] = true;
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            int i = queue.Dequeue(), x = i % Width, y = i / Width;
            for (int d = 0; d < 8; d++)
            {
                int nx = reverse ? x - Dx[d] : x + Dx[d], ny = reverse ? y - Dy[d] : y + Dy[d];
                if (IsBlockedCell(nx, ny) || !(reverse ? CanStep(nx, ny, d) : CanStep(x, y, d)))
                    continue;
                int j = ny * Width + nx;
                if (!seen[j])
                {
                    seen[j] = true;
                    queue.Enqueue(j);
                }
            }
        }
    }

    public bool IsBlockedCell(int cx, int cy) =>
        (uint)cx >= (uint)Width || (uint)cy >= (uint)Height || _blocked[cy * Width + cx] != 0;

    public int CellX(float x) => (int)MathF.Floor((x - Origin.X) / CellSize);

    public int CellY(float y) => (int)MathF.Floor((y - Origin.Y) / CellSize);

    public bool IsBlocked(Vector2 p) => IsBlockedCell(CellX(p.X), CellY(p.Y));

    public Vector2 CellCenter(int cx, int cy) => new(Origin.X + (cx + 0.5f) * CellSize, Origin.Y + (cy + 0.5f) * CellSize);

    /// <summary>Height of the ground at a position: its cell's, or the nearest free cell's. 0 on a flat map.</summary>
    public float GroundAt(Vector2 p)
    {
        if (_ground is null || !NearestFree(p, out int cx, out int cy))
            return 0;
        return _ground[cy * Width + cx];
    }

    /// <summary>Whether two points can see each other, in three dimensions where the map has the level's collision.</summary>
    public bool LineOfSight(Vector3 a, Vector3 b) =>
        Mesh is not null ? Mesh.LineOfSight(a, b) : LineOfSight(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));

    /// <summary>Distance along a ray to the first static triangle or active sight-blocking barrier, or <paramref name="maxDistance"/> if none.</summary>
    public float Raycast(Vector3 origin, Vector3 direction, float maxDistance, NavOverlaySnapshot? overlay = null)
    {
        float best = Mesh?.Raycast(origin, direction, maxDistance) ?? maxDistance;
        if (overlay is not { ActiveVolumes.Count: > 0 })
            return best;
        IReadOnlyList<BlockedVolume> volumes = overlay.ActiveVolumes;
        for (int i = 0; i < volumes.Count; i++)
        {
            BlockedVolume vol = volumes[i];
            if (!vol.BlocksSight || vol.IsCylinder)
                continue;
            float hit = Barriers?.Find(vol.BarrierId) is { Mesh.TriangleCount: > 0 } bm
                ? bm.Raycast(origin, direction, best)
                : vol.Raycast(origin, direction, best);
            if (hit < best)
                best = hit;
        }
        return best;
    }

    /// <summary>Whether two points can see each other, also testing active sight-blocking barriers in <paramref name="overlay"/>.</summary>
    public bool LineOfSight(Vector3 a, Vector3 b, NavOverlaySnapshot? overlay)
    {
        if (!LineOfSight(a, b))
            return false;
        if (overlay is not { ActiveVolumes.Count: > 0 })
            return true;
        Vector3 d = b - a;
        float length = d.Length();
        if (length < 1e-4f)
            return true;
        Vector3 dir = d / length;
        float limit = length - 0.02f;
        IReadOnlyList<BlockedVolume> volumes = overlay.ActiveVolumes;
        for (int i = 0; i < volumes.Count; i++)
        {
            BlockedVolume vol = volumes[i];
            if (!vol.BlocksSight || vol.IsCylinder)
                continue;
            float hit = Barriers?.Find(vol.BarrierId) is { Mesh.TriangleCount: > 0 } bm
                ? bm.Raycast(a, dir, length)
                : vol.Raycast(a, dir, length);
            if (hit < limit)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Where a body ends up walking from one point toward another a short
    /// step away: it slides along walls and stops at edges it cannot cross.
    /// </summary>
    public Vector2 Move(Vector2 from, Vector2 to)
    {
        float radius = BodyRadius;
        Vector2 at = from;
        Vector2 tryX = new(to.X, at.Y);
        if (CanCross(at, tryX, radius))
            at = tryX;
        Vector2 tryY = new(at.X, to.Y);
        if (CanCross(at, tryY, radius))
            at = tryY;
        return at;
    }

    private bool CanCross(Vector2 from, Vector2 to, float radius)
    {
        if (Collides(to.X, to.Y, radius))
            return false;
        int ax = CellX(from.X), ay = CellY(from.Y), bx = CellX(to.X), by = CellY(to.Y);
        if (ax == bx && ay == by)
            return true;
        if (Math.Abs(bx - ax) + Math.Abs(by - ay) != 1)
            return false; // more than one cell in a step
        return CanStep(ax, ay, bx > ax ? 0 : bx < ax ? 1 : by > ay ? 2 : 3);
    }

    public Vector2 CellCenter(int index) => CellCenter(index % Width, index / Width);

    public IEnumerable<MapPoint> PointsOf(MapPointKind kind) => _points.Where(p => p.Kind == kind);

    /// <summary>Whether a circle of the agent radius at this position overlaps a wall.</summary>
    public bool Collides(float x, float y, float radius = AgentRadius)
    {
        int x0 = CellX(x - radius), x1 = CellX(x + radius);
        int y0 = CellY(y - radius), y1 = CellY(y + radius);
        for (int cy = y0; cy <= y1; cy++)
        {
            for (int cx = x0; cx <= x1; cx++)
            {
                if (!IsBlockedCell(cx, cy))
                    continue;
                float nx = Math.Clamp(x, Origin.X + cx * CellSize, Origin.X + (cx + 1) * CellSize);
                float ny = Math.Clamp(y, Origin.Y + cy * CellSize, Origin.Y + (cy + 1) * CellSize);
                float dx = x - nx, dy = y - ny;
                if (dx * dx + dy * dy < radius * radius)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Distance along a ray on the ground plane to the first thing that
    /// cannot be walked through (a wall, or an edge between cells that do not
    /// connect), or <paramref name="maxDistance"/> if none is closer.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public float Raycast(Vector2 origin, Vector2 direction, float maxDistance)
    {
        Interlocked.Increment(ref RaysCast); // sight rays run on several threads at once
        float ox = (origin.X - Origin.X) / CellSize, oy = (origin.Y - Origin.Y) / CellSize;
        int cx = (int)MathF.Floor(ox), cy = (int)MathF.Floor(oy);
        if (IsBlockedCell(cx, cy))
            return 0;
        int stepX = direction.X > 0 ? 1 : -1, stepY = direction.Y > 0 ? 1 : -1;
        float tDeltaX = direction.X != 0 ? MathF.Abs(1 / direction.X) : float.PositiveInfinity;
        float tDeltaY = direction.Y != 0 ? MathF.Abs(1 / direction.Y) : float.PositiveInfinity;
        float tMaxX = direction.X > 0 ? (cx + 1 - ox) / direction.X
            : direction.X < 0 ? (cx - ox) / direction.X : float.PositiveInfinity;
        float tMaxY = direction.Y > 0 ? (cy + 1 - oy) / direction.Y
            : direction.Y < 0 ? (cy - oy) / direction.Y : float.PositiveInfinity;
        float maxT = maxDistance / CellSize;
        while (true)
        {
            float t;
            if (tMaxX < tMaxY)
            {
                t = tMaxX;
                if (t > maxT)
                    return maxDistance;
                if (_links is not null && (_links[cy * Width + cx] & (stepX > 0 ? 1 : 2)) == 0)
                    return t * CellSize;
                cx += stepX;
                tMaxX += tDeltaX;
            }
            else
            {
                t = tMaxY;
                if (t > maxT || float.IsPositiveInfinity(t))
                    return maxDistance;
                if (_links is not null && (_links[cy * Width + cx] & (stepY > 0 ? 4 : 8)) == 0)
                    return t * CellSize;
                cy += stepY;
                tMaxY += tDeltaY;
            }
            if (IsBlockedCell(cx, cy))
                return t * CellSize;
        }
    }

    public bool LineOfSight(Vector2 a, Vector2 b)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < 1e-4f)
            return true;
        return Raycast(a, d / length, length) >= length - 1e-3f;
    }

    /// <summary>Whether an agent-sized body can walk straight from a to b.</summary>
    public bool ClearPath(Vector2 a, Vector2 b)
    {
        Vector2 d = b - a;
        float length = d.Length();
        if (length < 1e-4f)
            return true;
        Vector2 dir = d / length;
        Vector2 side = new Vector2(-dir.Y, dir.X) * (BodyRadius + 0.05f);
        return Raycast(a, dir, length) >= length - 1e-3f
            && Raycast(a + side, dir, length) >= length - 1e-3f
            && Raycast(a - side, dir, length) >= length - 1e-3f;
    }

    /// <summary>The free cell at or nearest to a position, searching a few cells out.</summary>
    public bool NearestFree(Vector2 p, out int cx, out int cy)
    {
        int px = CellX(p.X), py = CellY(p.Y);
        for (int r = 0; r <= 4; r++)
        {
            for (int y = py - r; y <= py + r; y++)
            {
                for (int x = px - r; x <= px + r; x++)
                {
                    if (Math.Max(Math.Abs(x - px), Math.Abs(y - py)) != r || IsBlockedCell(x, y))
                        continue;
                    cx = x;
                    cy = y;
                    return true;
                }
            }
        }
        cx = cy = 0;
        return false;
    }

    /// <summary>Whether a body in a free cell can walk to its neighbour in direction <paramref name="d"/> (0 to 7).</summary>
    public bool CanStep(int cx, int cy, int d)
    {
        int nx = cx + Dx[d], ny = cy + Dy[d];
        if (IsBlockedCell(nx, ny))
            return false;
        if (_links is not null)
            return (_links[cy * Width + cx] & (1 << d)) != 0;
        // No cutting corners on diagonals.
        return d < 4 || (!IsBlockedCell(nx, cy) && !IsBlockedCell(cx, ny));
    }

    /// <summary>
    /// A* from a to b, then shortened so each leg is a straight walk. Returns
    /// false if no path was found within the node budget.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool FindPath(Vector2 from, Vector2 to, List<Vector2> path, int maxNodes = 40000) =>
        FindPath(from, to, path, maxNodes, CancellationToken.None);

    /// <summary>Returns free grid cell indices overlapping the oriented bounding box (in brain coordinates).</summary>
    public int[] CellsInObb(Vector3 center, Vector3 halfExtents, float yaw)
    {
        float cos = MathF.Cos(yaw), sin = MathF.Sin(yaw);
        float hx = halfExtents.X + BodyRadius, hy = halfExtents.Y + BodyRadius;
        float ex = hx * MathF.Abs(cos) + hy * MathF.Abs(sin);
        float ey = hx * MathF.Abs(sin) + hy * MathF.Abs(cos);
        int x0 = Math.Max(0, CellX(center.X - ex)), x1 = Math.Min(Width - 1, CellX(center.X + ex));
        int y0 = Math.Max(0, CellY(center.Y - ey)), y1 = Math.Min(Height - 1, CellY(center.Y + ey));
        List<int> cells = [];
        for (int cy = y0; cy <= y1; cy++)
        {
            for (int cx = x0; cx <= x1; cx++)
            {
                if (IsBlockedCell(cx, cy))
                    continue;
                Vector2 p = CellCenter(cx, cy);
                float dx = p.X - center.X, dy = p.Y - center.Y;
                float lx = dx * cos + dy * sin;
                float ly = -dx * sin + dy * cos;
                if (MathF.Abs(lx) <= hx && MathF.Abs(ly) <= hy)
                    cells.Add(cy * Width + cx);
            }
        }
        return [.. cells];
    }

    /// <summary>Returns free grid cell indices overlapping the cylinder footprint (in brain coordinates).</summary>
    public int[] CellsInCylinder(Vector3 center, float radiusM)
    {
        float r = radiusM + BodyRadius;
        int x0 = Math.Max(0, CellX(center.X - r)), x1 = Math.Min(Width - 1, CellX(center.X + r));
        int y0 = Math.Max(0, CellY(center.Y - r)), y1 = Math.Min(Height - 1, CellY(center.Y + r));
        float rSq = r * r;
        List<int> cells = [];
        for (int cy = y0; cy <= y1; cy++)
        {
            for (int cx = x0; cx <= x1; cx++)
            {
                if (IsBlockedCell(cx, cy))
                    continue;
                Vector2 p = CellCenter(cx, cy);
                float dx = p.X - center.X, dy = p.Y - center.Y;
                if (dx * dx + dy * dy <= rSq)
                    cells.Add(cy * Width + cx);
            }
        }
        return [.. cells];
    }

    /// <summary>
    /// A* from a to b, then shortened so each leg is a straight walk, cancellable via <paramref name="ct"/>.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool FindPath(Vector2 from, Vector2 to, List<Vector2> path, int maxNodes, CancellationToken ct) =>
        FindPath(from, to, path, maxNodes, ct, null);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool FindPath(Vector2 from, Vector2 to, List<Vector2> path, int maxNodes, CancellationToken ct, NavOverlaySnapshot? overlay, bool allowBreachable = false)
    {
        path.Clear();
        if (ct.IsCancellationRequested)
            return false;
        if (!NearestFree(from, out int sx, out int sy) || !NearestFree(to, out int tx, out int ty))
            return false;
        bool hasOverlay = overlay is { IsEmpty: false };
        int start = sy * Width + sx, goal = ty * Width + tx;
        if (hasOverlay && overlay!.IsCellBlocked(goal, allowBreachable))
            return false;
        Search search = _search.Value!;
        int[] cost = search.G ??= new int[Width * Height];
        int[] stamp = search.Stamp ??= new int[Width * Height];
        int[] parent = search.Parent ??= new int[Width * Height];
        int generation = ++search.Generation;
        PriorityQueue<int, int> open = search.Open;
        List<int> cells = search.Cells;
        open.Clear();
        cost[start] = 0;
        stamp[start] = generation;
        parent[start] = -1;
        open.Enqueue(start, Octile(sx, sy, tx, ty));
        bool found = false;
        int expanded = 0;
        int breachCost = (int)MathF.Round(2000f / MathF.Max(0.1f, CellSize));
        while (open.TryDequeue(out int current, out int priority))
        {
            if (current == goal)
            {
                found = true;
                break;
            }
            int cx = current % Width, cy = current / Width;
            int g = cost[current];
            if (priority > g + Octile(cx, cy, tx, ty))
                continue; // a better route to this cell was queued later
            if ((expanded & 255) == 0 && ct.IsCancellationRequested)
                return false;
            if (++expanded > maxNodes)
                break;
            for (int d = 0; d < 8; d++)
            {
                if (!CanStep(cx, cy, d))
                    continue;
                int nx = cx + Dx[d], ny = cy + Dy[d];
                int n = ny * Width + nx;
                int stepExtra = 0;
                if (hasOverlay)
                {
                    if (overlay!.IsCellBlocked(n, allowBreachable))
                        continue;
                    if (allowBreachable && overlay.CellAreas.TryGetValue(n, out byte area) && area == NavArea.Breachable)
                        stepExtra = breachCost;
                }
                int ng = g + (d < 4 ? 10 : 14) + stepExtra;
                if (stamp[n] == generation && cost[n] <= ng)
                    continue;
                stamp[n] = generation;
                cost[n] = ng;
                parent[n] = current;
                open.Enqueue(n, ng + Octile(nx, ny, tx, ty));
            }
        }
        if (!found || ct.IsCancellationRequested)
            return false;

        cells.Clear();
        for (int c = goal; c != -1; c = parent[c])
            cells.Add(c);
        cells.Reverse();
        Shorten(from, to, cells, path);
        return true;
    }

    /// <summary>
    /// A route's cells (start first, goal last) as waypoints: shortened so
    /// each leg is a straight walk, ending at <paramref name="to"/> itself
    /// when it can be walked to from the last one. Shared by
    /// <see cref="FindPath(Vector2, Vector2, List{Vector2}, int)"/> and a
    /// flow field's <see cref="FlowField.Route"/>; reads the map only, so any
    /// thread may call it.
    /// </summary>
    internal void Shorten(Vector2 from, Vector2 to, List<int> cells, List<Vector2> path)
    {
        Vector2 anchor = from;
        int i = 0;
        while (i < cells.Count - 1)
        {
            int j = Math.Min(cells.Count - 1, i + 32);
            for (; j > i + 1; j--)
            {
                if (ClearPath(anchor, CellCenter(cells[j])))
                    break;
            }
            anchor = CellCenter(cells[j]);
            path.Add(anchor);
            i = j;
        }
        if (path.Count == 0)
            path.Add(CellCenter(cells[^1]));
        if (!IsBlocked(to) && ClearPath(path[^1], to))
            path[^1] = to;
    }

    private static int Octile(int x, int y, int tx, int ty)
    {
        int dx = Math.Abs(x - tx), dy = Math.Abs(y - ty);
        return 10 * (dx + dy) - 6 * Math.Min(dx, dy);
    }

    /// <summary>Walking distance from every cell to a target, shared by everyone heading there.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public FlowField BuildFlowField(Vector2 target) => BuildFlowField(target, null);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public FlowField BuildFlowField(Vector2 target, NavOverlaySnapshot? overlay)
    {
        int[] dist = new int[Width * Height];
        Array.Fill(dist, int.MaxValue);
        if (!NearestFree(target, out int tx, out int ty))
            return new GridFlowField(this, dist, target);
        bool hasOverlay = overlay is { IsEmpty: false };
        PriorityQueue<int, int> queue = new();
        int goal = ty * Width + tx;
        dist[goal] = 0;
        queue.Enqueue(goal, 0);
        while (queue.TryDequeue(out int current, out int priority))
        {
            if (priority > dist[current])
                continue;
            int cx = current % Width, cy = current / Width;
            for (int d = 0; d < 8; d++)
            {
                // The field runs backward from the target, so the step that matters is the neighbour's into this cell.
                int nx = cx + Dx[d], ny = cy + Dy[d];
                if (IsBlockedCell(nx, ny) || !CanStep(nx, ny, Opposite[d]))
                    continue;
                int n = ny * Width + nx;
                if (hasOverlay && overlay!.IsCellBlocked(n))
                    continue;
                int nd = priority + (d < 4 ? 10 : 14);
                if (nd >= dist[n])
                    continue;
                dist[n] = nd;
                queue.Enqueue(n, nd);
            }
        }
        return new GridFlowField(this, dist, target);
    }

    /// <summary>
    /// Walking distance in metres from a start to every cell (infinity where
    /// it cannot be walked to), the opposite way round from a flow field: off a
    /// one-way drop counts, back up it does not. For offline use; not tuned for mid-match calls.
    /// </summary>
    public float[] DistancesFrom(Vector2 start)
    {
        float[] metres = new float[Width * Height];
        Array.Fill(metres, float.PositiveInfinity);
        if (!NearestFree(start, out int sx, out int sy))
            return metres;
        int[] dist = new int[Width * Height];
        Array.Fill(dist, int.MaxValue);
        PriorityQueue<int, int> queue = new();
        int first = sy * Width + sx;
        dist[first] = 0;
        queue.Enqueue(first, 0);
        while (queue.TryDequeue(out int current, out int priority))
        {
            if (priority > dist[current])
                continue;
            int cx = current % Width, cy = current / Width;
            for (int d = 0; d < 8; d++)
            {
                if (!CanStep(cx, cy, d))
                    continue;
                int n = (cy + Dy[d]) * Width + cx + Dx[d];
                int nd = priority + (d < 4 ? 10 : 14);
                if (nd >= dist[n])
                    continue;
                dist[n] = nd;
                queue.Enqueue(n, nd);
            }
        }
        for (int i = 0; i < dist.Length; i++)
        {
            if (dist[i] != int.MaxValue)
                metres[i] = dist[i] * 0.1f * CellSize;
        }
        return metres;
    }

    internal int BestNeighbour(int[] dist, int cx, int cy)
    {
        int best = -1, bestDist = dist[cy * Width + cx];
        for (int d = 0; d < 8; d++)
        {
            if (!CanStep(cx, cy, d))
                continue;
            int n = (cy + Dy[d]) * Width + cx + Dx[d];
            if (dist[n] < bestDist)
            {
                bestDist = dist[n];
                best = n;
            }
        }
        return best;
    }

    public byte[] Serialize()
    {
        using MemoryStream stream = new();
        using (BinaryWriter w = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            // Version 3 added the navigation mesh, version 4 each point's floor height, version 5 optional
            // soft concealment, version 6 toggleable barrier geometry,
            // version 7 the special moves' links. Without any of those the package stays v2 or v4.
            int version = Moves is not null ? 7 : Barriers is not null ? 6 : Concealment is not null ? 5 : Nav is null ? 2 : 4;
            w.Write(version);
            w.Write(Id);
            w.Write(Width);
            w.Write(Height);
            w.Write(CellSize);
            w.Write(Origin.X);
            w.Write(Origin.Y);
            w.Write(_blocked);
            w.Write(_ground is not null);
            if (_ground is not null)
                w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(_ground.AsSpan()));
            w.Write(_links is not null);
            if (_links is not null)
                w.Write(_links);
            w.Write(Mesh is not null);
            Mesh?.Write(w);
            if (version >= 5)
            {
                w.Write(Nav is not null);
                Nav?.Write(w);
            }
            else if (Nav is not null)
                Nav.Write(w);
            w.Write(_points.Count);
            foreach (MapPoint p in _points)
            {
                w.Write((byte)p.Kind);
                w.Write(p.Team);
                w.Write(p.Id);
                w.Write(p.Position.X);
                w.Write(p.Position.Y);
                w.Write(p.Radius);
                if (version >= 4)
                    w.Write(p.Height);
            }
            if (version >= 6)
            {
                w.Write(Concealment is not null);
                Concealment?.Write(w);
                if (version >= 7)
                    w.Write(Barriers is not null);
                Barriers?.Write(w);
                Moves?.Write(w);
            }
            else if (version >= 5)
                Concealment!.Write(w);
        }
        return stream.ToArray();
    }

    // ---- Questions with heights: answered on the navigation mesh when the package has one, else on the grid. ----

    /// <summary>Whether the brain's movement questions go to the navigation mesh.</summary>
    public bool OnMesh => Nav is not null;

    /// <summary>A point on the grid's ground, with its height.</summary>
    public Vector3 OnGround(Vector2 p) => new(p, HasGround ? GroundAt(p) : 0);

    /// <summary>Distances to a target from everywhere: over the mesh by floor, or over the grid.</summary>
    public FlowField BuildFlowField(Vector3 target) => BuildFlowField(target, null);

    public FlowField BuildFlowField(Vector3 target, NavOverlaySnapshot? overlay) =>
        Nav is { } nav ? nav.BuildFlowField(target, OnGround, overlay) : BuildFlowField(new Vector2(target.X, target.Y), overlay);

    /// <summary>[guess] Searches one vehicle route may take to get round solid things the walkers' mesh crosses.</summary>
    public const int VehicleRouteRounds = 6;
    /// <summary>[guess] The first stretch of a route (m) not checked: the hull may stand against something already, and its own backing off handles that.</summary>
    private const float VehicleRouteFreeStart = 3f;

    /// <summary>
    /// A route for a vehicle of half width <paramref name="halfWidth"/> (<see cref="NavMap.VehicleRoute(Vector3, Vector3, float, List{Vector3}, CancellationToken, NavOverlaySnapshot?)"/>),
    /// checked against the level's solid geometry (2026-12-21). The walkers' mesh crosses thin
    /// things a hull cannot (a fence or a rail one cell wide, a low pipe): drivers wedged
    /// again and again on a 35 m diagonal fence at their base's gate, which the route went straight
    /// through. Each leg is cast along at bumper height (<see cref="GroundVehicle.BumperHeight"/>)
    /// down its middle and both edges; where one is blocked, the floor round that point is avoided
    /// and the route searched again, up to <see cref="VehicleRouteRounds"/> times; the last one
    /// found is kept either way. The points met are added to <paramref name="solid"/> for the
    /// caller to remember (<see cref="NavMap.MarkVehicleStuck"/>) on its own thread, so routes
    /// searched at the same time on other threads never see each other's findings half made.
    /// On a package without a mesh or collision, as before.
    /// </summary>
    public bool VehicleRoute(Vector3 from, Vector3 to, float halfWidth, List<Vector3> corners, CancellationToken ct, NavOverlaySnapshot? overlay, int maxNodes = 40000,
        List<Vector3>? solid = null, bool water = false)
    {
        if (Nav is not { } nav)
            return FindPath(from, to, corners, maxNodes, ct, overlay);
        HashSet<long>? avoid = null;
        for (int round = 0; ; round++)
        {
            if (!nav.VehicleRoute(from, to, halfWidth, corners, ct, overlay, avoid, water))
                return false;
            if (Mesh is null || round + 1 >= VehicleRouteRounds || !FirstSolidOnRoute(from, corners, halfWidth, overlay, out Vector3 hit))
                return true;
            avoid ??= [];
            nav.PolygonsNear(hit, halfWidth + VehicleSolidMargin, avoid);
            solid?.Add(hit);
        }
    }

    /// <summary>[guess] How far round a solid point met by a vehicle route (beyond the hull's half width) the floor is avoided, m.</summary>
    public const float VehicleSolidMargin = 1.5f;

    /// <summary>The first point on a vehicle route where the hull's middle or edges, at bumper height, meet the level's geometry.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool FirstSolidOnRoute(Vector3 from, List<Vector3> corners, float halfWidth, NavOverlaySnapshot? overlay, out Vector3 hit)
    {
        hit = default;
        Vector3 previous = from;
        float travelled = 0f;
        foreach (Vector3 corner in corners)
        {
            Vector2 a = new(previous.X, previous.Y), b = new(corner.X, corner.Y);
            float length = Vector2.Distance(a, b);
            travelled += length;
            // A leg that climbs or drops more than a hull takes (a bank the mesh lays as one long polygon, so the
            // per-polygon steepness cost misses it): as solid as a wall [2026-12-21: e.g. a steep ramp across a narrow gateway, 3 m up in 4 m].
            if (length > 0.05f && travelled > VehicleRouteFreeStart
                && MathF.Abs(corner.Z - previous.Z) > length * MathF.Tan(NavMap.SteepDeg * MathF.PI / 180f) + 0.3f)
            {
                hit = Vector3.Lerp(previous, corner, 0.5f);
                return true;
            }
            if (length > 0.05f && travelled > VehicleRouteFreeStart)
            {
                Vector2 dir = (b - a) / length, side = new(-dir.Y, dir.X);
                float za = GroundVehicle.GroundUnder(this, a, previous.Z) + GroundVehicle.BumperHeight;
                float zb = GroundVehicle.GroundUnder(this, b, corner.Z) + GroundVehicle.BumperHeight;
                // Down the middle only: a thing across the way (a fence, a rail) crosses it; the hull's edges grazing
                // a wall the body slides along were found 500-650 times a match and bent every later route (tried).
                for (int k = 0; k <= 0; k++)
                {
                    Vector2 off = side * (k * 0.9f * halfWidth);
                    Vector3 p0 = new(a + off, za), p1 = new(b + off, zb);
                    Vector3 d = p1 - p0;
                    float l = d.Length();
                    if (l < 1e-3f)
                        continue;
                    // From a little before the leg's start: a thing standing exactly on a route point is met by neither leg otherwise.
                    Vector3 u = d / l;
                    p0 -= u * 0.25f;
                    l += 0.25f;
                    float at = Raycast(p0, u, l, overlay);
                    if (at < l - 0.05f)
                    {
                        Vector3 point = p0 + u * at;
                        hit = new Vector3(point.X - off.X, point.Y - off.Y, previous.Z + (corner.Z - previous.Z) * (at / l));
                        return true;
                    }
                }
            }
            previous = corner;
        }
        return false;
    }

    /// <summary>A route between two points as its waypoints, with heights; false when there is none.</summary>
    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes = 40000) =>
        FindPath(from, to, path, maxNodes, CancellationToken.None, null);

    /// <summary>A route between two points as its waypoints, with heights, cancellable via <paramref name="ct"/>.</summary>
    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, CancellationToken ct) =>
        FindPath(from, to, path, maxNodes, ct, null);

    public bool FindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, CancellationToken ct, NavOverlaySnapshot? overlay, bool allowBreachable = false, float breachableCost = 200f)
    {
        if (ct.IsCancellationRequested)
        {
            path.Clear();
            return false;
        }
        if (Nav is { } nav)
            return nav.FindPath(from, to, path, ct, overlay, allowBreachable, breachableCost);
        List<Vector2> flat = [];
        path.Clear();
        if (!FindPath(new Vector2(from.X, from.Y), new Vector2(to.X, to.Y), flat, maxNodes, ct, overlay, allowBreachable))
            return false;
        foreach (Vector2 p in flat)
            path.Add(OnGround(p));
        return true;
    }

    /// <summary>Whether a body can walk straight from one point to the other (on the mesh: along the floor it stands on).</summary>
    public bool ClearPath(Vector3 a, Vector3 b) => ClearPath(a, b, null);

    public bool ClearPath(Vector3 a, Vector3 b, NavOverlaySnapshot? overlay) =>
        Nav is { } nav
            ? nav.StraightWalk(a, b, overlay)
            : ClearPath(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y)) && (overlay is null or { IsEmpty: true } || !overlay.SegmentIntersectsBlocked(a, b, BodyRadius));

    /// <summary>Whether the way between two points is open at ground level (the grid's line of sight; on the mesh, a straight walk).</summary>
    public bool OpenLine(Vector3 a, Vector3 b) => OpenLine(a, b, null);

    public bool OpenLine(Vector3 a, Vector3 b, NavOverlaySnapshot? overlay) =>
        Nav is { } nav
            ? nav.StraightWalk(a, b, overlay)
            : LineOfSight(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y)) && (overlay is null or { IsEmpty: true } || !overlay.SegmentIntersectsBlocked(a, b, BodyRadius));

    /// <summary>Whether a body can stand at a point.</summary>
    public bool Standable(Vector3 feet) => Standable(feet, null);

    public bool Standable(Vector3 feet, NavOverlaySnapshot? overlay) =>
        Nav is { } nav
            ? nav.Standable(feet, overlay)
            : !Collides(feet.X, feet.Y, BodyRadius) && (overlay is null or { IsEmpty: true } || !overlay.PointBlocked(feet, BodyRadius));

    /// <summary>Whether there is walkable floor at a point (on the grid: the cell is free, whatever room a body has).</summary>
    public bool OnFloor(Vector3 feet) => OnFloor(feet, null);

    public bool OnFloor(Vector3 feet, NavOverlaySnapshot? overlay) =>
        Nav is { } nav
            ? nav.Standable(feet, overlay)
            : !IsBlocked(new Vector2(feet.X, feet.Y)) && (overlay is null or { IsEmpty: true } || !overlay.PointBlocked(feet, 0f));

    /// <summary>The floor nearest a point (on the grid: the nearest free cell, a few cells out).</summary>
    public bool SnapToFloor(Vector3 point, out Vector3 floor) => SnapToFloor(point, out floor, null);

    public bool SnapToFloor(Vector3 point, out Vector3 floor, NavOverlaySnapshot? overlay)
    {
        if (Nav is { } nav)
            return nav.Snap(point, 4f, out floor, overlay);
        floor = default;
        if (!NearestFree(new Vector2(point.X, point.Y), out int cx, out int cy))
            return false;
        floor = OnGround(CellCenter(cx, cy));
        return overlay is null or { IsEmpty: true } || !overlay.PointBlocked(floor, BodyRadius);
    }

    /// <summary>
    /// Where a body coming straight down from <paramref name="at"/> (a parachute) ends up:
    /// the first collision under it that has walkable floor (on the navigation mesh, in
    /// use) within 1.5 m, with that floor's polygon. Collision with none, such as a
    /// leaning tree trunk or a pole, does not hold it: it slides off and keeps falling,
    /// as a game's physics pushes a person off. With no such floor anywhere below it takes
    /// the first collision (polygon 0): a height, and no place to land; on a package without
    /// a mesh, the grid's ground. False when nothing at all is under the point.
    /// Where a parachutist may touch down is <see cref="OpenLanding"/>.
    /// </summary>
    public bool LandingUnder(Vector3 at, out float height, out long polygon)
    {
        polygon = 0;
        height = 0;
        if (Mesh is not { } mesh)
        {
            height = GroundAt(new Vector2(at.X, at.Y));
            return true;
        }
        float first = float.NaN;
        Vector3 from = at;
        for (int hits = 0; hits < 64; hits++)
        {
            float down = mesh.Raycast(from, -Vector3.UnitZ, 400f);
            if (down >= 400f)
                break;
            Vector3 hit = from - new Vector3(0, 0, down);
            if (float.IsNaN(first))
                first = hit.Z;
            if (Nav is not { } nav)
                break; // the grid has one floor: the first collision is it
            if (nav.Floor(hit, out long p, out Vector3 floor, across: 1.5f, below: 1.5f, above: 1f))
            {
                polygon = p;
                height = floor.Z;
                return true;
            }
            from = hit - new Vector3(0, 0, 0.05f);
        }
        if (float.IsNaN(first))
            return false;
        height = first;
        return true;
    }

    /// <summary>How far over a falling body still counts as sky, metres: what stands higher than it is no floor to it.</summary>
    private const float SkyM = 60f;
    /// <summary>Rings of points tried round a body for a place to land: how far apart, and how many points on each.</summary>
    private const float LandingRingM = 2.5f;
    private const int LandingRays = 12;

    /// <summary>
    /// Whether a body coming down at <paramref name="at"/> (under a canopy) may touch down there: the first thing under the
    /// open sky is floor a body can walk, with a way on from it to the main ground. False on a roof or a ledge with no way
    /// off, and over a room, whose floor is under a roof. (2026-12-27: fifteen players of one match landed on such roofs and
    /// stood there to the end of it.)
    /// </summary>
    public bool OpenLanding(Vector3 at, out Vector3 floor, out long polygon) => OpenLanding(at, out floor, out polygon, out _);

    /// <summary>As the other, with the height of the first thing under the open sky, floor or not; not a number where there is nothing.</summary>
    public bool OpenLanding(Vector3 at, out Vector3 floor, out long polygon, out float surface)
    {
        polygon = 0;
        Vector2 p = new(at.X, at.Y);
        if (Mesh is not { } mesh || Nav is not { } nav)
        {
            floor = new Vector3(p, GroundAt(p));
            surface = floor.Z;
            return !IsBlocked(p);
        }
        floor = default;
        surface = float.NaN;
        float down = mesh.Raycast(at + new Vector3(0, 0, SkyM), -Vector3.UnitZ, 400f + SkyM);
        if (down >= 400f + SkyM)
            return false;
        Vector3 hit = at + new Vector3(0, 0, SkyM - down);
        surface = hit.Z;
        return hit.Z <= at.Z + 0.6f
            && nav.Floor(hit, out polygon, out floor, across: 0.4f, below: 0.6f, above: 0.6f)
            && nav.LeadsToMainGround(polygon);
    }

    /// <summary>
    /// The nearest place to <paramref name="at"/> where a falling body may touch down (<see cref="OpenLanding"/>), within
    /// <paramref name="reach"/>: one with nothing between if there is any, among those as near the one the body is already
    /// moving toward. What <paramref name="refuse"/> says no to (out of bounds, a vehicle) is none.
    /// </summary>
    public bool NearestOpenLanding(Vector3 at, float reach, Vector2 moving, Func<Vector2, bool>? refuse, out Vector3 floor, out long polygon)
    {
        floor = default;
        polygon = 0;
        Vector2 p = new(at.X, at.Y);
        Vector3 chest = at + new Vector3(0, 0, 1f);
        bool any = false;
        for (float r = LandingRingM; r <= reach; r += LandingRingM)
        {
            float best = float.MinValue;
            bool clear = false;
            for (int k = 0; k < LandingRays; k++)
            {
                (float sin, float cos) = MathF.SinCos(k * MathF.Tau / LandingRays);
                Vector2 way = new(cos, sin), there = p + way * r;
                if (refuse?.Invoke(there) == true || !OpenLanding(new Vector3(there, at.Z), out Vector3 f, out long q))
                    continue;
                bool open = Mesh is not { } mesh || mesh.LineOfSight(chest, new Vector3(there, chest.Z));
                if (any && !open)
                    continue; // one behind something is known already, and nearer
                float score = (open ? 100f : 0f) + Vector2.Dot(way, moving);
                if (score <= best)
                    continue;
                (best, clear, floor, polygon) = (score, open, f, q);
            }
            if (clear)
                return true;
            any |= best > float.MinValue;
        }
        return any;
    }

    /// <summary>The height of the floor at a point nearest a given height (on the grid there is only the one).</summary>
    public float FloorHeight(Vector2 p, float near)
    {
        if (Nav is { } nav && nav.Floor(new Vector3(p, near), out _, out Vector3 floor, across: 1f, below: 3f, above: 2f))
            return floor.Z;
        return HasGround ? GroundAt(p) : 0;
    }

    /// <summary>
    /// The same map with a navigation mesh added (the map tool builds the mesh
    /// after the grid), and optionally its points replaced (the map tool's
    /// roam and camp points found on the mesh, with their floors).
    /// </summary>
    public GridMap WithNav(NavMap nav, List<MapPoint>? points = null) => new(Id, Width, Height, CellSize, _blocked, points ?? _points, Origin, _ground, _links, Mesh, nav, Concealment, Barriers, Moves);

    /// <summary>The same map with soft concealment volumes attached (or cleared when null).</summary>
    public GridMap WithConcealment(ConcealmentMap? concealment) => new(Id, Width, Height, CellSize, _blocked, _points, Origin, _ground, _links, Mesh, Nav, concealment, Barriers, Moves);

    /// <summary>The same map with toggleable barrier geometry attached (or cleared when null).</summary>
    public GridMap WithBarriers(BarrierGeometryMap? barriers) => new(Id, Width, Height, CellSize, _blocked, _points, Origin, _ground, _links, Mesh, Nav, Concealment, barriers, Moves);

    /// <summary>The same map with the links of the game's special moves attached (or cleared when null).</summary>
    public GridMap WithMoves(MoveLinkMap? moves) => new(Id, Width, Height, CellSize, _blocked, _points, Origin, _ground, _links, Mesh, Nav, Concealment, Barriers, moves);

    /// <summary>Where a point is, with its floor's height: its own (version 4) or the grid's ground under it.</summary>
    public Vector3 PointAt(MapPoint p) => float.IsNaN(p.Height) ? OnGround(p.Position) : new Vector3(p.Position, p.Height);

    public static GridMap Deserialize(byte[] data)
    {
        using BinaryReader r = new(new MemoryStream(data), Encoding.UTF8);
        int version = r.ReadUInt32() == Magic ? r.ReadInt32() : -1;
        if (version is not (>= 2 and <= 7))
            throw new InvalidDataException("not a grid map package of a version this build reads (2 to 7)");
        string id = r.ReadString();
        int width = r.ReadInt32(), height = r.ReadInt32();
        float cellSize = r.ReadSingle();
        Vector2 origin = new(r.ReadSingle(), r.ReadSingle());
        byte[] blocked = r.ReadBytes(width * height);
        float[]? ground = null;
        if (r.ReadBoolean())
        {
            ground = new float[width * height];
            r.BaseStream.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(ground.AsSpan()));
        }
        byte[]? links = r.ReadBoolean() ? r.ReadBytes(width * height) : null;
        TriangleMesh? mesh = r.ReadBoolean() ? TriangleMesh.Read(r) : null;
        NavMap? nav = version >= 5 ? (r.ReadBoolean() ? NavMap.Read(r) : null) : version >= 3 ? NavMap.Read(r) : null;
        int count = r.ReadInt32();
        List<MapPoint> points = new(count);
        for (int i = 0; i < count; i++)
        {
            MapPointKind kind = (MapPointKind)r.ReadByte();
            byte team = r.ReadByte();
            int pid = r.ReadInt32();
            float x = r.ReadSingle(), y = r.ReadSingle(), radius = r.ReadSingle();
            float z = version >= 4 ? r.ReadSingle() : float.NaN;
            points.Add(new MapPoint(kind, team, pid, new Vector2(x, y), radius, z));
        }
        ConcealmentMap? concealment = version >= 6 ? (r.ReadBoolean() ? ConcealmentMap.Read(r) : null) : version >= 5 ? ConcealmentMap.Read(r) : null;
        BarrierGeometryMap? barriers = version >= 7 ? (r.ReadBoolean() ? BarrierGeometryMap.Read(r) : null) : version >= 6 ? BarrierGeometryMap.Read(r) : null;
        MoveLinkMap? moves = version >= 7 ? MoveLinkMap.Read(r) : null;
        return new GridMap(id, width, height, cellSize, blocked, points, origin, ground, links, mesh, nav, concealment, barriers, moves);
    }

    private string? _hash;

    public string Hash() => _hash ??= Convert.ToHexStringLower(SHA256.HashData(Serialize()));
}

/// <summary>
/// Distances to one target over the whole map, and the way to walk there
/// from anywhere: on the grid (<see cref="GridFlowField"/>), or over the
/// navigation mesh, where a position's height says which floor it is on.
/// </summary>
public abstract class FlowField
{
    public abstract Vector2 Target { get; }
    public abstract float TargetHeight { get; }

    /// <summary>Walking distance to the target in metres from feet at this point, or infinity if it cannot be reached.</summary>
    public abstract float DistanceFrom(Vector3 position);

    /// <summary>A point on the ground plane to walk straight at, from feet at this point.</summary>
    public abstract Vector2 SteerPoint(Vector3 position, int lookahead = 10);

    /// <summary>
    /// The whole route from feet at <paramref name="from"/> to the target, as
    /// its corners with heights (the first is the next to walk to, the last
    /// the target), read back from the field instead of searched for: the
    /// same shape <see cref="GridMap.FindPath(Vector3, Vector3, List{Vector3}, int)"/>
    /// gives. False when the target cannot be walked to from there. Reads
    /// only, so any thread may call it.
    /// </summary>
    public abstract bool Route(Vector3 from, List<Vector3> corners);

    /// <summary>The same, from a point on the grid's ground (no height known).</summary>
    public float DistanceFrom(Vector2 position) => DistanceFrom(Ground(position));

    public Vector2 SteerPoint(Vector2 position, int lookahead = 10) => SteerPoint(Ground(position), lookahead);

    protected abstract Vector3 Ground(Vector2 position);
}

/// <summary>Distances to one target over the grid's cells.</summary>
public sealed class GridFlowField(GridMap map, int[] distance, Vector2 target) : FlowField
{
    public override Vector2 Target { get; } = target;
    public override float TargetHeight => map.HasGround ? map.GroundAt(Target) : 0;
    protected override Vector3 Ground(Vector2 position) => new(position, 0);

    public override float DistanceFrom(Vector3 position) => DistanceOnGrid(new Vector2(position.X, position.Y));

    public override Vector2 SteerPoint(Vector3 position, int lookahead = 10) => SteerOnGrid(new Vector2(position.X, position.Y), lookahead);

    public override bool Route(Vector3 from, List<Vector3> corners)
    {
        corners.Clear();
        Vector2 start = new(from.X, from.Y);
        if (!map.NearestFree(start, out int cx, out int cy))
            return false;
        int cell = cy * map.Width + cx;
        if (distance[cell] == int.MaxValue)
            return false;
        // Downhill to the target cell: every step is strictly nearer, so this ends.
        List<int> cells = [cell];
        while (distance[cell] > 0)
        {
            cell = map.BestNeighbour(distance, cell % map.Width, cell / map.Width);
            if (cell < 0)
                return false;
            cells.Add(cell);
        }
        List<Vector2> flat = [];
        map.Shorten(start, Target, cells, flat);
        foreach (Vector2 p in flat)
            corners.Add(map.OnGround(p));
        return true;
    }

    private float DistanceOnGrid(Vector2 position)
    {
        if (!map.NearestFree(position, out int cx, out int cy))
            return float.PositiveInfinity;
        int d = distance[cy * map.Width + cx];
        return d == int.MaxValue ? float.PositiveInfinity : d * 0.1f * map.CellSize;
    }

    /// <summary>
    /// A point to walk straight at: as far down the route as can be reached
    /// in a straight line, up to <paramref name="lookahead"/> cells.
    /// </summary>
    private Vector2 SteerOnGrid(Vector2 position, int lookahead)
    {
        if (!map.NearestFree(position, out int cx, out int cy))
            return position;
        int cell = cy * map.Width + cx;
        if (distance[cell] == int.MaxValue)
            return position;
        Vector2 best = map.CellCenter(cell);
        bool first = true;
        for (int step = 0; step < lookahead; step++)
        {
            int next = map.BestNeighbour(distance, cell % map.Width, cell / map.Width);
            if (next < 0)
            {
                if (map.ClearPath(position, Target))
                    best = Target;
                break;
            }
            cell = next;
            Vector2 centre = map.CellCenter(cell);
            // The first step is always taken so a body pressed against a corner still moves.
            if (!first && !map.ClearPath(position, centre))
                break;
            best = centre;
            first = false;
        }
        return best;
    }
}

public interface IMapStore
{
    GridMap? Find(string id, string hash);
}

public sealed class MemoryMapStore : IMapStore
{
    private readonly Dictionary<string, GridMap> _maps = [];

    public void Add(GridMap map) => _maps[map.Id + ":" + map.Hash()] = map;

    public GridMap? Find(string id, string hash) => _maps.GetValueOrDefault(id + ":" + hash);
}

/// <summary>Map packages as files named <c>id-hash.bbmap</c> in one folder, and tracks beside them as <c>id-hash.bbtrack</c>.</summary>
public sealed class DirectoryMapStore(string directory) : IMapStore
{
    public static string FileName(string id, string hash) => $"{id}-{hash}.bbmap";

    public string Save(GridMap map)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FileName(map.Id, map.Hash()));
        File.WriteAllBytes(path, map.Serialize());
        return path;
    }

    public GridMap? Find(string id, string hash)
    {
        if (Read(id, hash, FileName(id, hash)) is not { } data)
            return null;
        GridMap map = GridMap.Deserialize(data);
        return map.Hash() == hash ? map : null;
    }

    public static string TrackFileName(string id, string hash) => $"{id}-{hash}{TrackPackage.Extension}";

    public string Save(TrackPackage track)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, TrackFileName(track.Id, track.Hash()));
        File.WriteAllBytes(path, track.Serialize());
        return path;
    }

    public TrackPackage? FindTrack(string id, string hash)
    {
        if (Read(id, hash, TrackFileName(id, hash)) is not { } data)
            return null;
        TrackPackage track = TrackPackage.Deserialize(data);
        return track.Hash() == hash ? track : null;
    }

    private byte[]? Read(string id, string hash, string file)
    {
        if (id.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || hash.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;
        string path = Path.Combine(directory, file);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }
}
