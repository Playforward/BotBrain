using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using DotRecast.Recast.Geom;
using DotRecast.Recast.Toolset;
using DotRecast.Recast.Toolset.Builder;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast;

namespace BotBrain.MapTool;

/// <summary>
/// Builds a level's navigation mesh with Recast (DotRecast): every floor a
/// body fits on, then one-way links down every ledge it can drop off (by the
/// grid's own rule, <see cref="AddDrops"/>), then the mesh again with those
/// links in it.
/// </summary>
internal static class NavMeshBuild
{
    /// <summary>
    /// The body: 0.25 m radius (Recast narrows the floor by this much from
    /// every wall, rounded up to cells; at 0.4 m MAG's one-metre doorways
    /// closed and a defenders' spawn on kennicott was walled in), 1.8 m tall,
    /// 0.45 m steps as the grid allows, drops of up to 4 m as the grid
    /// allows, 0.25 m cells.
    /// </summary>
    public static readonly NavMap.Body Default = new(Radius: 0.25f, Height: 1.8f, Climb: 0.45f, MaxDrop: 4f, CellSize: 0.25f);

    public static NavMap Build(TriangleMesh mesh, NavMap.Body body, out double seconds) => Build(mesh, body, [], out seconds);

    /// <summary>
    /// A game's jump, for one-way jump links (<see cref="AddJumps"/>): the speed up a jump starts with (m/s), the
    /// game's gravity (m/s2), and how a body steers across in the air from a standstill (acceleration m/s2, top speed
    /// m/s). The game's numbers, given by its map build (map tool --jump); the body flies the same arc.
    /// </summary>
    public sealed record JumpSpec(float SpeedUp, float Gravity, float AirAccel, float AirMax)
    {
        /// <summary>How high the arc's top is above the take-off.</summary>
        public float Top => SpeedUp * SpeedUp / (2 * Gravity);

        /// <summary>Seconds until the arc comes down through <paramref name="rise"/> m above the take-off (NaN: never that high).</summary>
        public float TimeTo(float rise)
        {
            float disc = SpeedUp * SpeedUp - 2 * Gravity * rise;
            return disc < 0 ? float.NaN : (SpeedUp + MathF.Sqrt(disc)) / Gravity;
        }

        /// <summary>How far across a body gets in <paramref name="t"/> s from a standstill.</summary>
        public float Across(float t)
        {
            float toTop = AirMax / AirAccel;
            return t <= toTop ? 0.5f * AirAccel * t * t : 0.5f * AirAccel * toTop * toTop + AirMax * (t - toTop);
        }

        /// <summary>Height above the take-off after <paramref name="t"/> s.</summary>
        public float Height(float t) => SpeedUp * t - 0.5f * Gravity * t * t;
    }

    /// <summary>The jump the next builds look for links with (null: none).</summary>
    public static JumpSpec? Jump;

    /// <summary>
    /// A ladder exported by a game's map build: its foot, where a
    /// climber steps off at the top, the way a climber faces it (brain yaw: radians,
    /// 0 along +x, counter-clockwise), and whether it can be climbed down too.
    /// </summary>
    public sealed record LadderSpec(Vector3 Bottom, Vector3 Top, float FacingYaw, bool Bidirectional = true, float Radius = 0.5f);

    /// <summary>A body of swimmable water: its box (x, y, z min and max) and the height of its surface.</summary>
    public sealed record WaterSpec(Vector3 Min, Vector3 Max, float SurfaceZ);

    /// <summary>
    /// [guess, all] What low cover a body vaults: an obstacle
    /// <see cref="MinHeight"/> to <see cref="MaxHeight"/> m over the floor and at most
    /// <see cref="MaxThickness"/> m through, with floor at about the same height
    /// (<see cref="MaxStep"/>) on the far side.
    /// </summary>
    public sealed record VaultSpec(float MinHeight = 0.45f, float MaxHeight = 1.35f, float MaxThickness = 1.2f, float MaxStep = 0.6f);

    /// <summary>The traversal descriptors of a level (map tool --traversal / --vault): ladders, water, and whether to look for vaults.</summary>
    public sealed record TraversalSpec(IReadOnlyList<LadderSpec> Ladders, IReadOnlyList<WaterSpec> Water, VaultSpec? Vault);

    /// <summary>The traversal the next builds add (null: none, as before 2026-12-16).</summary>
    public static TraversalSpec? Traversal;
    /// <summary>How many vault links, ladder links and water volumes the last build added, and the ladders it could not place.</summary>
    public static int Vaults, Ladders, WaterVolumes, LaddersSkipped;
    /// <summary>How many jump links the last build added.</summary>
    public static int Jumps;

    /// <summary>As <see cref="Build(TriangleMesh, NavMap.Body, out double)"/>, with one-way links of the caller's
    /// besides the drops (<see cref="NavMap.WaysOff"/>: the way off a floor bodies land on from the air).</summary>
    public static NavMap Build(TriangleMesh mesh, NavMap.Body body, IReadOnlyList<(Vector3 From, Vector3 To)> links, out double seconds) =>
        Build(mesh, body, links, Traversal, out seconds);

    /// <summary>As <see cref="Build(TriangleMesh, NavMap.Body, IReadOnlyList{ValueTuple{Vector3, Vector3}}, out double)"/>, with the level's traversal given (null: none) rather than taken from <see cref="Traversal"/>.</summary>
    public static NavMap Build(TriangleMesh mesh, NavMap.Body body, IReadOnlyList<(Vector3 From, Vector3 To)> links, TraversalSpec? traversal, out double seconds)
    {
        Stopwatch clock = Stopwatch.StartNew();
        ReadOnlySpan<Vector3> vertices = mesh.Vertices;
        ReadOnlySpan<int> triangles = mesh.Triangles;
        int waterVerts = (traversal?.Water.Count ?? 0) * 4;
        float[] v = new float[(vertices.Length + waterVerts) * 3];
        for (int i = 0; i < vertices.Length; i++)
        {
            v[i * 3] = vertices[i].X;
            v[i * 3 + 1] = vertices[i].Z;
            v[i * 3 + 2] = vertices[i].Y;
        }
        // Level collision is not wound consistently, and Recast drops faces that point down:
        // turn every triangle up. (The swap to y-up reverses the winding, hence the < 0.)
        int[] f = new int[triangles.Length + waterVerts / 4 * 6];
        for (int i = 0; i < triangles.Length; i += 3)
        {
            Vector3 a = vertices[triangles[i]], b = vertices[triangles[i + 1]], c = vertices[triangles[i + 2]];
            bool keep = Vector3.Cross(b - a, c - a).Z < 0;
            f[i] = triangles[i];
            f[i + 1] = keep ? triangles[i + 1] : triangles[i + 2];
            f[i + 2] = keep ? triangles[i + 2] : triangles[i + 1];
        }
        // Water: a surface to stand on, for Recast only (sight is unchanged), wound up
        // (the swap to y-up reverses the winding, as above).
        if (traversal is not null)
        {
            int vi = vertices.Length, fi = triangles.Length;
            foreach (WaterSpec w in traversal.Water)
            {
                Vector3[] corners = [new(w.Min.X, w.Min.Y, w.SurfaceZ), new(w.Max.X, w.Min.Y, w.SurfaceZ), new(w.Max.X, w.Max.Y, w.SurfaceZ), new(w.Min.X, w.Max.Y, w.SurfaceZ)];
                for (int k = 0; k < 4; k++)
                {
                    v[(vi + k) * 3] = corners[k].X;
                    v[(vi + k) * 3 + 1] = corners[k].Z;
                    v[(vi + k) * 3 + 2] = corners[k].Y;
                }
                int[] quad = [vi, vi + 2, vi + 1, vi, vi + 3, vi + 2];
                quad.CopyTo(f, fi);
                vi += 4;
                fi += 6;
            }
        }
        RcSampleInputGeomProvider geometry = new(v, f);
        WaterVolumes = 0;
        if (traversal is not null)
        {
            foreach (WaterSpec w in traversal.Water)
            {
                // Recast's x, z: the box's outline. The bed under the surface is no floor (a body swims, it does
                // not walk the bottom); the surface, from half a metre under it to a quarter over, is swimming.
                float[] outline = [w.Min.X, 0, w.Min.Y, w.Max.X, 0, w.Min.Y, w.Max.X, 0, w.Max.Y, w.Min.X, 0, w.Max.Y];
                geometry.AddConvexVolume(outline, w.Min.Z - 1f, w.SurfaceZ - 0.5f, new RcAreaModification(0));
                geometry.AddConvexVolume(outline, w.SurfaceZ - 0.5f, w.SurfaceZ + 0.25f, new RcAreaModification(NavMap.SwimArea)); // not a deck or bank 0.3 m over it
                WaterVolumes++;
            }
        }
        RcNavMeshBuildSettings settings = new()
        {
            cellSize = body.CellSize,
            cellHeight = 0.2f,
            agentHeight = body.Height,
            agentRadius = body.Radius,
            agentMaxClimb = body.Climb,
            agentMaxSlope = 50f, // as the grid's MinLevelness 0.64
            minRegionSize = 8,
            mergedRegionSize = 20,
            edgeMaxLen = 12f,
            edgeMaxError = 1.3f,
            vertsPerPoly = 6,
            detailSampleDist = 6f,
            detailSampleMaxError = 1f,
            tiled = true,
            tileSize = 64,
            keepInterResults = false,
            buildAll = true,
        };
        NavMeshBuildResult first = new TileNavMeshBuilder().Build(geometry, settings);
        Drops = AddDrops(first.NavMesh, mesh, geometry, body);
        Jumps = Jump is { } jump ? AddJumps(first.NavMesh, mesh, geometry, body, jump) : 0;
        Vaults = traversal?.Vault is { } vault ? AddVaults(first.NavMesh, mesh, geometry, body, vault) : 0;
        Ladders = LaddersSkipped = 0;
        if (traversal is not null)
            AddLadders(first.NavMesh, geometry, traversal.Ladders);
        foreach ((Vector3 from, Vector3 to) in links)
            geometry.AddOffMeshConnection(NavMap.ToRecast(from), NavMap.ToRecast(to), 0.3f, false, NavMap.DropArea, 8);
        NavMeshBuildResult second = new TileNavMeshBuilder().Build(geometry, settings);
        seconds = clock.Elapsed.TotalSeconds;
        return new NavMap(second.NavMesh, body);
    }

    /// <summary>
    /// Where bodies land from spawn points in the air: the first collision straight
    /// under each point more than <paramref name="above"/> metres over it, as both
    /// bodies bring a parachute down (the sandbox's and the MAG body's LandingUnder).
    /// Points on or near a floor give none.
    /// </summary>
    public static List<Vector3> Landings(TriangleMesh mesh, IEnumerable<Vector3> spawns, float above = 2f)
    {
        List<Vector3> landings = [];
        foreach (Vector3 at in spawns)
        {
            float down = mesh.Raycast(at, -Vector3.UnitZ, 400f);
            if (down < 400f && down > above)
                landings.Add(at - new Vector3(0, 0, down));
        }
        return landings;
    }

    /// <summary>How many drop links the last build added (for the map tool's report).</summary>
    public static int Drops;
    /// <summary>How many drops the last build left out for crossing a tile's edge.</summary>
    public static int CrossTileDrops;

    /// <summary>
    /// One-way drop links by the grid's rule (MeshMapBuilder): along every
    /// outer edge of the floors, a floor 0.6 m to <see cref="NavMap.Body.MaxDrop"/>
    /// below, 0.6 to 2 m out from the edge, with the way across clear at
    /// knee, waist and chest height and the way down clear. One link per
    /// metre of edge. Recast's own jump-link tool looked for the landing
    /// closer in and missed ledges the grid crossed (a 2.2 m one on
    /// cosmodrome sent defenders 370 m round instead of 100 m straight).
    /// </summary>
    private static int AddDrops(DtNavMesh nav, TriangleMesh mesh, RcSampleInputGeomProvider geometry, NavMap.Body body)
    {
        DtNavMeshQuery query = new(nav);
        DtQueryDefaultFilter filter = new();
        HashSet<long> taken = [];
        // Out to 2 m: a body stepping off at a run carries about 3 m forward on a 3 m fall, and a
        // wall top between an edge and the floor below (cosmodrome's spawn side) puts the floor 1.5 m out.
        float[] reach = [0.6f, 0.9f, 1.2f, 1.6f, 2.0f];
        float[] probes = [0.5f, 1.0f, 1.5f];
        int added = 0;
        CrossTileDrops = 0;
        for (int t = 0; t < nav.GetMaxTiles(); t++)
        {
            if (nav.GetTile(t)?.data is not { header: not null } data)
                continue;
            for (int p = 0; p < data.header.polyCount; p++)
            {
                DtPoly poly = data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND)
                    continue;
                Vector3 Vert(int k) => NavMap.FromRecast(new RcVec3f(data.verts[poly.verts[k] * 3], data.verts[poly.verts[k] * 3 + 1], data.verts[poly.verts[k] * 3 + 2]));
                Vector3 centre = default;
                for (int k = 0; k < poly.vertCount; k++)
                    centre += Vert(k) / poly.vertCount;
                for (int k = 0; k < poly.vertCount; k++)
                {
                    if (poly.neis[k] != 0)
                        continue; // a neighbour (in this tile or the next): not an outer edge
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
                        foreach (float d in reach)
                        {
                            Vector2 out2 = new Vector2(edge.X, edge.Y) + outward * d;
                            // A floor below, under the point out there.
                            query.FindNearestPoly(NavMap.ToRecast(new Vector3(out2, edge.Z - (0.6f + body.MaxDrop) / 2)), new RcVec3f(0.15f, (body.MaxDrop - 0.6f) / 2 + 0.05f, 0.15f),
                                filter, out long landRef, out RcVec3f landR, out bool over);
                            if (landRef == 0 || !over)
                                continue;
                            Vector3 land = NavMap.FromRecast(landR);
                            float drop = edge.Z - land.Z;
                            if (drop < 0.6f || drop > body.MaxDrop)
                                continue;
                            bool clear = true;
                            foreach (float h in probes)
                                clear &= mesh.LineOfSight(edge + new Vector3(0, 0, h), new Vector3(out2, edge.Z + h));
                            clear &= mesh.LineOfSight(new Vector3(out2, edge.Z + 0.5f), new Vector3(out2, land.Z + 0.3f));
                            if (!clear)
                                break; // something in the way out there: no further try on this spot either
                            long key = ((long)MathF.Floor(edge.X) << 40) ^ ((long)MathF.Floor(edge.Y) << 20) ^ (long)MathF.Floor(edge.Z * 2);
                            // Both ends in one tile: DotRecast overflows a tile's links connecting a drop that lands
                            // in the next tile (IndexOutOfRange in ConnectExtOffMeshLinks: Panama with 5.5 m drops and
                            // its objective structures, 2026-12-05). A drop across a tile's edge is left out.
                            nav.CalcTileLoc(NavMap.ToRecast(edge), out int etx, out int ety);
                            nav.CalcTileLoc(NavMap.ToRecast(land), out int ltx, out int lty);
                            if (etx != ltx || ety != lty)
                            {
                                CrossTileDrops++;
                                break;
                            }
                            if (taken.Add(key))
                            {
                                geometry.AddOffMeshConnection(NavMap.ToRecast(edge), NavMap.ToRecast(land), 0.3f, false, NavMap.DropArea, 8);
                                added++;
                            }
                            break;
                        }
                    }
                }
            }
        }
        return added;
    }

    /// <summary>
    /// One-way jump links: along every outer edge of the floors (as <see cref="AddDrops"/>), a floor out to 3 m that a
    /// jump from a standstill at the edge reaches, by the game's <see cref="JumpSpec"/>: up onto a ledge (0.45 m up
    /// to 0.25 m under the arc's top), across a gap at about the same height, or down over something a body cannot
    /// step off past (a railing: the straight way out blocked at knee height, which <see cref="AddDrops"/> refuses).
    /// The arc, sampled every 0.1 s at the feet + 0.3 m and the head (1.7 m), must be clear, and the landing must
    /// have the body's height of room. One link per half metre of edge: the highest landing found there.
    /// Like drops, a jump whose two ends are in different tiles is left out (DotRecast overflows on those).
    /// </summary>
    private static int AddJumps(DtNavMesh nav, TriangleMesh mesh, RcSampleInputGeomProvider geometry, NavMap.Body body, JumpSpec jump)
    {
        DtNavMeshQuery query = new(nav);
        DtQueryDefaultFilter filter = new();
        HashSet<long> taken = [];
        float[] reach = [0.5f, 0.8f, 1.2f, 1.6f, 2.0f, 2.5f, 3.0f];
        float topRise = jump.Top - 0.25f;
        int added = 0;
        for (int t = 0; t < nav.GetMaxTiles(); t++)
        {
            if (nav.GetTile(t)?.data is not { header: not null } data)
                continue;
            for (int p = 0; p < data.header.polyCount; p++)
            {
                DtPoly poly = data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND)
                    continue;
                Vector3 Vert(int k) => NavMap.FromRecast(new RcVec3f(data.verts[poly.verts[k] * 3], data.verts[poly.verts[k] * 3 + 1], data.verts[poly.verts[k] * 3 + 2]));
                Vector3 centre = default;
                for (int k = 0; k < poly.vertCount; k++)
                    centre += Vert(k) / poly.vertCount;
                for (int k = 0; k < poly.vertCount; k++)
                {
                    if (poly.neis[k] != 0)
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
                        long key = ((long)MathF.Floor(edge.X * 2) << 40) ^ ((long)MathF.Floor(edge.Y * 2) << 20) ^ (long)MathF.Floor(edge.Z * 2);
                        if (taken.Contains(key))
                            continue;
                        bool blockedLow = !mesh.LineOfSight(edge + new Vector3(0, 0, 0.5f), new Vector3(new Vector2(edge.X, edge.Y) + outward * 0.8f, edge.Z + 0.5f));
                        Vector3? best = null;
                        foreach (float d in reach)
                        {
                            Vector2 out2 = new Vector2(edge.X, edge.Y) + outward * d;
                            // Floors out there, from the highest a jump reaches down to the drop limit, in 0.5 m bands.
                            for (float rise = topRise; rise >= -body.MaxDrop; rise -= 0.5f)
                            {
                                query.FindNearestPoly(NavMap.ToRecast(new Vector3(out2, edge.Z + rise)), new RcVec3f(0.15f, 0.26f, 0.15f),
                                    filter, out long landRef, out RcVec3f landR, out bool over);
                                if (landRef == 0 || !over)
                                    continue;
                                Vector3 land = NavMap.FromRecast(landR);
                                float dz = land.Z - edge.Z;
                                if (dz > topRise || dz < -body.MaxDrop)
                                    continue;
                                // Up: worth a jump past a step. Level: a gap (d past the edge). Down: only over something (else it is a drop).
                                bool up = dz >= body.Climb, level = MathF.Abs(dz) < body.Climb && d >= 0.8f, down = dz <= -body.Climb && blockedLow;
                                if (!up && !level && !down)
                                    continue;
                                float time = jump.TimeTo(dz);
                                if (float.IsNaN(time) || jump.Across(time) < d)
                                    continue;
                                if (best is { } bb && bb.Z >= land.Z)
                                    continue;
                                if (!Clear(mesh, edge, land, jump, time, body.Height))
                                    continue;
                                nav.CalcTileLoc(NavMap.ToRecast(edge), out int etx, out int ety);
                                nav.CalcTileLoc(NavMap.ToRecast(land), out int ltx, out int lty);
                                if (etx != ltx || ety != lty)
                                    continue;
                                best = land;
                            }
                        }
                        if (best is { } to && taken.Add(key))
                        {
                            geometry.AddOffMeshConnection(NavMap.ToRecast(edge), NavMap.ToRecast(to), 0.3f, false, NavMap.JumpArea, 8);
                            added++;
                        }
                    }
                }
            }
        }
        return added;
    }

    /// <summary>
    /// Ladder links, from the game's own ladders: each foot and top
    /// put on the floor within a metre of it (a top straight over its foot is moved
    /// half a metre the way the climber faces, onto the floor a climber steps off on),
    /// two-way unless the ladder says otherwise. A ladder with no floor at an end, or
    /// whose ends are in different tiles (DotRecast overflows on those, as drops), is
    /// left out and counted in <see cref="LaddersSkipped"/>.
    /// </summary>
    private static void AddLadders(DtNavMesh nav, RcSampleInputGeomProvider geometry, IReadOnlyList<LadderSpec> ladders)
    {
        DtNavMeshQuery query = new(nav);
        DtQueryDefaultFilter filter = new();
        bool Snap(Vector3 p, out Vector3 floor)
        {
            query.FindNearestPoly(NavMap.ToRecast(p), new RcVec3f(0.6f, 1f, 0.6f), filter, out long r, out RcVec3f at, out _);
            floor = NavMap.FromRecast(at);
            return r != 0;
        }
        foreach (LadderSpec ladder in ladders)
        {
            Vector3 top = ladder.Top;
            if (Vector2.Distance(new Vector2(top.X, top.Y), new Vector2(ladder.Bottom.X, ladder.Bottom.Y)) < 0.3f)
                top += new Vector3(MathF.Cos(ladder.FacingYaw) * 0.5f, MathF.Sin(ladder.FacingYaw) * 0.5f, 0);
            if (!Snap(ladder.Bottom, out Vector3 foot) || !Snap(top, out Vector3 head) || head.Z - foot.Z < 1f)
            {
                LaddersSkipped++;
                continue;
            }
            nav.CalcTileLoc(NavMap.ToRecast(foot), out int ax, out int ay);
            nav.CalcTileLoc(NavMap.ToRecast(head), out int bx, out int by);
            if (ax != bx || ay != by)
            {
                LaddersSkipped++;
                continue;
            }
            geometry.AddOffMeshConnection(NavMap.ToRecast(foot), NavMap.ToRecast(head), ladder.Radius, ladder.Bidirectional, NavMap.LadderArea, 8);
            Ladders++;
        }
    }

    /// <summary>
    /// Vault links over low cover: along every outer edge of the floors
    /// (as <see cref="AddDrops"/>), a raised obstacle starting within 0.7 m out, between
    /// <see cref="VaultSpec.MinHeight"/> and <see cref="VaultSpec.MaxHeight"/> over the floor
    /// and at most <see cref="VaultSpec.MaxThickness"/> through, floor at about the same
    /// height just beyond it, the way over clear 0.4 m and 1 m above its top, and no
    /// short walk round already (a walk under 4 m longer than straight across is left to
    /// walking). One-way from this side; the far side's own edge adds the way back. One
    /// link per half metre of edge; none across a tile's edge (DotRecast overflows on those).
    /// </summary>
    private static int AddVaults(DtNavMesh nav, TriangleMesh mesh, RcSampleInputGeomProvider geometry, NavMap.Body body, VaultSpec spec)
    {
        DtNavMeshQuery query = new(nav);
        DtQueryDefaultFilter filter = new();
        NavMap walker = new(nav, body);
        HashSet<long> taken = [];
        int added = 0;
        for (int t = 0; t < nav.GetMaxTiles(); t++)
        {
            if (nav.GetTile(t)?.data is not { header: not null } data)
                continue;
            for (int p = 0; p < data.header.polyCount; p++)
            {
                DtPoly poly = data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND || poly.GetArea() == NavMap.SwimArea)
                    continue;
                Vector3 Vert(int k) => NavMap.FromRecast(new RcVec3f(data.verts[poly.verts[k] * 3], data.verts[poly.verts[k] * 3 + 1], data.verts[poly.verts[k] * 3 + 2]));
                Vector3 centre = default;
                for (int k = 0; k < poly.vertCount; k++)
                    centre += Vert(k) / poly.vertCount;
                for (int k = 0; k < poly.vertCount; k++)
                {
                    if (poly.neis[k] != 0)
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
                        long key = ((long)MathF.Floor(edge.X * 2) << 40) ^ ((long)MathF.Floor(edge.Y * 2) << 20) ^ (long)MathF.Floor(edge.Z * 2);
                        if (taken.Contains(key))
                            continue;
                        // The obstacle's profile out from the edge, every 0.1 m: the highest surface under 2.2 m over the floor.
                        float startT = -1, endT = -1, peak = 0;
                        for (float d = 0.05f; d <= 0.7f + spec.MaxThickness + 0.2f; d += 0.1f)
                        {
                            Vector2 at = new Vector2(edge.X, edge.Y) + outward * d;
                            float from = edge.Z + 2.2f;
                            float down = mesh.Raycast(new Vector3(at, from), -Vector3.UnitZ, 4f);
                            float rise = from - down - edge.Z;
                            if (startT < 0)
                            {
                                if (rise >= spec.MinHeight)
                                    startT = d;
                                else if (d > 0.7f)
                                    break;
                                peak = MathF.Max(peak, rise);
                                continue;
                            }
                            if (rise >= 0.3f)
                            {
                                peak = MathF.Max(peak, rise);
                                continue;
                            }
                            endT = d;
                            break;
                        }
                        if (startT < 0 || endT < 0 || peak < spec.MinHeight || peak > spec.MaxHeight || endT - startT > spec.MaxThickness)
                            continue;
                        Vector2 beyond = new Vector2(edge.X, edge.Y) + outward * (endT + body.Radius + 0.15f);
                        query.FindNearestPoly(NavMap.ToRecast(new Vector3(beyond, edge.Z)), new RcVec3f(0.2f, spec.MaxStep, 0.2f), filter,
                            out long landRef, out RcVec3f landR, out bool over);
                        if (landRef == 0 || !over)
                            continue;
                        Vector3 land = NavMap.FromRecast(landR);
                        if (MathF.Abs(land.Z - edge.Z) > spec.MaxStep)
                            continue;
                        float top = MathF.Max(edge.Z, land.Z) + peak;
                        if (!mesh.LineOfSight(new Vector3(edge.X, edge.Y, top + 0.4f), new Vector3(land.X, land.Y, top + 0.4f))
                            || !mesh.LineOfSight(new Vector3(edge.X, edge.Y, top + 1f), new Vector3(land.X, land.Y, top + 1f)))
                            continue;
                        nav.CalcTileLoc(NavMap.ToRecast(edge), out int etx, out int ety);
                        nav.CalcTileLoc(NavMap.ToRecast(land), out int ltx, out int lty);
                        if (etx != ltx || ety != lty)
                            continue;
                        float straight = Vector3.Distance(edge, land);
                        if (walker.WalkLength(edge, land) < straight + 4f)
                            continue;
                        taken.Add(key);
                        geometry.AddOffMeshConnection(NavMap.ToRecast(edge), NavMap.ToRecast(land), 0.3f, false, NavMap.VaultArea, 8);
                        added++;
                    }
                }
            }
        }
        return added;
    }

    /// <summary>The jump's arc from <paramref name="from"/> to <paramref name="to"/> in <paramref name="time"/> s is
    /// clear at the feet + 0.3 m and the head, and the landing has <paramref name="height"/> of room.</summary>
    private static bool Clear(TriangleMesh mesh, Vector3 from, Vector3 to, JumpSpec jump, float time, float height)
    {
        Vector2 a = new(from.X, from.Y), b = new(to.X, to.Y);
        float total = jump.Across(time);
        Vector3 last = from;
        int steps = Math.Max(2, (int)MathF.Ceiling(time / 0.1f));
        for (int i = 1; i <= steps; i++)
        {
            float t = time * i / steps;
            float f = total > 1e-4f ? MathF.Min(1f, jump.Across(t) / total) : 1f;
            Vector3 now = new(Vector2.Lerp(a, b, f), i == steps ? to.Z : from.Z + jump.Height(t));
            foreach (float h in (ReadOnlySpan<float>)[0.3f, 1.7f])
                if (!mesh.LineOfSight(last + new Vector3(0, 0, h), now + new Vector3(0, 0, h)))
                    return false;
            last = now;
        }
        // The landing is the first floor under the arc there (a body comes down onto the first floor it meets: a
        // floor under another, e.g. a basement below the street, is not reachable by jumping down onto it).
        // Checked around the landing too: a body that comes down beside a higher floor's rim lands on the rim.
        float top = MathF.Max(from.Z, to.Z) + jump.Top;
        foreach (Vector2 off in (ReadOnlySpan<Vector2>)[Vector2.Zero, new(0.45f, 0), new(-0.45f, 0), new(0, 0.45f), new(0, -0.45f)])
        {
            float down = mesh.Raycast(new Vector3(b + off, top), -Vector3.UnitZ, top - to.Z + 1f);
            if (top - down > to.Z + 0.35f)
                return false;
        }
        return mesh.LineOfSight(to + new Vector3(0, 0, 0.1f), to + new Vector3(0, 0, height));
    }
}
