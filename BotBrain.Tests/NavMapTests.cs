using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>The navigation mesh (NavMap, the map tool's NavMeshBuild): floors above floors, and the package that carries them.</summary>
public class NavMapTests
{
    /// <summary>
    /// A 40 m square of ground; over its middle, an upper floor 4 m up
    /// (a slab, 10 by 10 m, its underside 3.8 m up); a ramp from the ground
    /// to its east edge; and, off to the side, a roof with no way onto it.
    /// </summary>
    private static TriangleMesh TwoStoreys()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Flat(float x0, float y0, float x1, float y1, float z) => Quad(new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z));
        Flat(0, 0, 40, 40, 0);
        Flat(15, 15, 25, 25, 4);         // the upper floor
        Flat(15, 15, 25, 25, 3.8f);      // its underside
        Quad(new(25, 16, 4), new(35, 16, 0), new(35, 19, 0), new(25, 19, 4)); // ramp, about 22 degrees
        Flat(2, 30, 8, 36, 6);           // a roof on nothing, out of reach
        Flat(2, 30, 8, 36, 5.8f);
        return new TriangleMesh([.. v], [.. t]);
    }

    [Fact]
    public void Both_floors_exist_over_the_same_spot_and_the_upper_one_is_reached_by_the_ramp()
    {
        NavMap nav = NavMeshBuild.Build(TwoStoreys(), NavMeshBuild.Default, out _);
        Assert.True(nav.Floor(new Vector3(20, 20, 0.5f), out _, out Vector3 ground, across: 0.5f, below: 1f, above: 0.5f));
        Assert.True(nav.Floor(new Vector3(20, 20, 4.5f), out _, out Vector3 upper, across: 0.5f, below: 1f, above: 0.5f));
        Assert.InRange(ground.Z, -0.3f, 0.3f);
        Assert.InRange(upper.Z, 3.7f, 4.3f);

        float walk = nav.WalkLength(new Vector3(5, 5, 0), upper);
        Assert.True(float.IsFinite(walk), "the upper floor can be walked to");
        Assert.True(walk > Vector2.Distance(new(5, 5), new(20, 20)) + 10f, $"by way of the ramp, not straight up: {walk:F1} m");

        int before = nav.Count().Polygons;
        int kept = nav.KeepReachable([new Vector3(5, 5, 0)]);
        Assert.True(kept < before, "the roof nobody can reach is switched off");
        Assert.True(float.IsPositiveInfinity(nav.WalkLength(new Vector3(5, 5, 0), new Vector3(5, 33, 6))));
        Assert.True(float.IsFinite(nav.WalkLength(new Vector3(5, 5, 0), upper)));
    }

    /// <summary>
    /// A steep stair (a smooth ramp in a level's collision) is walked from end to end, however steep a stair people build and
    /// wherever it falls on the mesh's cells. With heights told apart by 0.2 m, until 2026-12-26, each of these had a gap
    /// across it every few metres, and what stood at the top could not be reached.
    /// </summary>
    [Theory]
    [InlineData(38f, 0f)]
    [InlineData(40f, 0f)]
    [InlineData(40f, 30f)]
    [InlineData(41.5f, 0.1f)]
    public void A_steep_stair_is_walked_from_end_to_end(float degrees, float turned)
    {
        const float Rise = 7f;
        float run = Rise / MathF.Tan(degrees * MathF.PI / 180f), turn = turned * MathF.PI / 180f;
        Vector3 At(float x, float y, float z) => new(30 + MathF.Cos(turn) * x - MathF.Sin(turn) * y, 30 + MathF.Sin(turn) * x + MathF.Cos(turn) * y, z);
        Vector3[] v =
        [
            new(0, 0, 0), new(60, 0, 0), new(60, 60, 0), new(0, 60, 0),
            At(0, -1.5f, 0), At(run, -1.5f, Rise), At(run, 1.5f, Rise), At(0, 1.5f, 0),              // the stair
            At(run, -4, Rise), At(run + 8, -4, Rise), At(run + 8, 4, Rise), At(run, 4, Rise),        // the floor it leads to
        ];
        NavMap nav = NavMeshBuild.Build(new TriangleMesh(v, [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7, 8, 9, 10, 8, 10, 11]), NavMeshBuild.Default, out _);
        float up = nav.WalkLength(At(-5, 0, 0), At(run + 4, 0, Rise));
        Assert.InRange(up, run + 9f, run + 20f);
    }

    /// <summary>
    /// A sheet of water that goes on under a hill: the part below the hill is no floor, though one could walk in at its
    /// side. The open part is, and so is what lies under a bridge.
    /// </summary>
    [Fact]
    public void A_flat_sheet_is_no_floor_where_it_goes_on_under_a_hill()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Flat(float x0, float y0, float x1, float y1, float z)
        {
            int i = v.Count;
            v.AddRange([new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z)]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        Flat(0, 0, 120, 120, 0);     // two triangles of 7200 m2
        Flat(60, 0, 120, 120, 5);    // the hill over half of it, open at its side
        Flat(15, 40, 25, 80, 5);     // a bridge
        TriangleMesh mesh = new([.. v], [.. t]);
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        Vector3 start = new(5, 5, 0), hidden = new(100, 60, 0), bridge = new(20, 60, 0), open = new(50, 100, 0);
        nav.KeepReachable([start]);
        Assert.True(float.IsFinite(nav.WalkLength(start, hidden)), "without the rule one walks in under the hill");
        HashSet<long> buried = nav.BuriedFloor(mesh, out List<(Vector3 Middle, float Area)> patches);
        nav.KeepReachable([start], buried);
        Assert.InRange(Assert.Single(patches).Area, 6000, 7500);
        Assert.True(float.IsPositiveInfinity(nav.WalkLength(start, hidden)));
        Assert.True(float.IsFinite(nav.WalkLength(start, bridge)));
        Assert.True(float.IsFinite(nav.WalkLength(start, open)));
    }

    /// <summary>
    /// Feet on the ground under the upper floor, asked with a tall reach
    /// upward: the floor is the one under the feet, not the one nearer the
    /// middle of the reach. Detour's nearest-polygon query measures from that
    /// middle and keeps the first floor within a step of it, so where two floors
    /// overlap a few centimetres apart the brain planned from one while the body
    /// stood on the other.
    /// </summary>
    [Fact]
    public void The_floor_found_is_the_one_nearest_the_feet_not_the_middle_of_the_reach()
    {
        NavMap nav = TwoStoreysNav();
        Assert.True(nav.Floor(new Vector3(20, 20, 0.05f), out long low, out Vector3 ground, across: 0.5f, below: 0.5f, above: 6f));
        Assert.InRange(ground.Z, -0.3f, 0.3f);
        Assert.True(nav.Floor(new Vector3(20, 20, 3.95f), out long high, out Vector3 upper, across: 0.5f, below: 6f, above: 0.5f));
        Assert.InRange(upper.Z, 3.7f, 4.3f);
        Assert.NotEqual(low, high);
    }

    [Fact]
    public void Floor_rejects_polygons_outside_the_query_box_despite_tile_clamping()
    {
        NavMap nav = TwoStoreysNav();
        Assert.False(nav.Floor(new Vector3(20, 20, -40f), out _, out _, across: 1f, below: 3f, above: 0.5f));
        Assert.False(nav.Floor(new Vector3(20, 20, 44f), out _, out _, across: 1f, below: 3f, above: 0.5f));
        Assert.False(nav.Floor(new Vector3(55, 20, 0.5f), out _, out _, across: 1.5f, below: 2.5f, above: 0.5f));
    }

    /// <summary>
    /// A drop zone 30 m over a platform 6 m up (too high to drop off) whose one way
    /// out is a 1 m gap onto a second platform 0.3 m lower (too little for a drop
    /// link, too wide for the mesh to join), which a ramp joins to the ground.
    /// Live, 2026-11-23: attackers landed on such a floor, it was switched off as
    /// unreachable from the spawns, and they stayed there all match.
    /// </summary>
    [Fact]
    public void A_floor_under_a_drop_zone_is_kept_and_gets_a_way_off_when_nothing_joins_it()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Slab(float x0, float y0, float x1, float y1, float z)
        {
            Quad(new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z));
            Quad(new(x0, y0, z - 0.2f), new(x1, y0, z - 0.2f), new(x1, y1, z - 0.2f), new(x0, y1, z - 0.2f));
        }
        Quad(new(0, 0, 0), new(50, 0, 0), new(50, 50, 0), new(0, 50, 0));
        Slab(5, 30, 11, 36, 6f);            // where the drop zone lands
        Slab(12, 30, 18, 36, 5.7f);         // 1 m on, 0.3 m lower
        Quad(new(18, 30, 5.7f), new(33, 30, 0), new(33, 36, 0), new(18, 36, 5.7f)); // its ramp to the ground
        TriangleMesh mesh = new([.. v], [.. t]);
        Vector3 spawn = new(40, 10, 0.5f), dropZone = new(8, 33, 36);

        List<Vector3> landings = NavMeshBuild.Landings(mesh, [spawn, dropZone]);
        Vector3 landing = Assert.Single(landings);
        Assert.InRange(landing.Z, 5.9f, 6.1f);

        // As before: nothing joins the landing floor to the spawn's, and keeping only what the spawn reaches switches it off.
        NavMap before = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        Assert.True(float.IsPositiveInfinity(before.WalkLength(landing, spawn)), "the gap is not joined by the mesh itself");

        NavMap fresh = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        List<(Vector3 From, Vector3 To)> ways = fresh.WaysOff([spawn], landings, mesh.LineOfSight);
        (Vector3 from, Vector3 to) = Assert.Single(ways);
        Assert.InRange(from.X, 10.2f, 11.1f); // the floor stops the body's radius, in cells, short of the platform's edge
        Assert.InRange(to.X, 11.9f, 13.5f);
        Assert.InRange(to.Z, 5.5f, 5.9f);

        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, ways, out _);
        nav.KeepReachable([spawn, landing]);
        Assert.True(float.IsFinite(nav.WalkLength(landing, spawn)), "a body that lands there can walk to the spawn's side");
        Assert.True(nav.Standable(landing + new Vector3(0, 0, 0.1f)), "the landing floor is kept");

        // A landing that does join up gets no link.
        Assert.Empty(fresh.WaysOff([spawn], NavMeshBuild.Landings(mesh, [new Vector3(15, 33, 36)]), mesh.LineOfSight));
    }

    /// <summary>
    /// A route search answers "no" at once where no route can be (2026-12-02):
    /// the landing floor of the scene above is joined to the ground by its
    /// one-way way off only, so a route leads down from it and none up to it.
    /// Before, the "up" search covered the whole mesh first (1.4–2.5 s on Elk
    /// Bay); the answer is the same, and the "down" route is still found.
    /// </summary>
    [Fact]
    public void No_route_leads_up_to_a_floor_left_only_by_a_one_way_drop()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Slab(float x0, float y0, float x1, float y1, float z)
        {
            Quad(new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z));
            Quad(new(x0, y0, z - 0.2f), new(x1, y0, z - 0.2f), new(x1, y1, z - 0.2f), new(x0, y1, z - 0.2f));
        }
        Quad(new(0, 0, 0), new(50, 0, 0), new(50, 50, 0), new(0, 50, 0));
        Slab(5, 30, 11, 36, 6f);
        Slab(12, 30, 18, 36, 5.7f);
        Quad(new(18, 30, 5.7f), new(33, 30, 0), new(33, 36, 0), new(18, 36, 5.7f));
        TriangleMesh mesh = new([.. v], [.. t]);
        Vector3 spawn = new(40, 10, 0.5f);
        List<Vector3> landings = NavMeshBuild.Landings(mesh, [spawn, new Vector3(8, 33, 36)]);
        NavMap fresh = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, fresh.WaysOff([spawn], landings, mesh.LineOfSight), out _);
        nav.KeepReachable([spawn, landings[0]]);
        List<Vector3> route = [];
        Assert.True(nav.FindPath(landings[0], spawn, route, TestContext.Current.CancellationToken), "down from the landing floor");
        Assert.NotEmpty(route);
        Assert.False(nav.FindPath(spawn, landings[0], route, TestContext.Current.CancellationToken), "no way up to it");
        Assert.Empty(route);
        Assert.True(nav.FindPath(spawn, new Vector3(25, 33, 3f), route, TestContext.Current.CancellationToken), "the ramp is still reached from the ground");
    }

    /// <summary>
    /// A parachutist (both bodies' LandingUnder) lands on the first floor a body can
    /// walk, not on whatever collision it meets first: a leaning pole 0.4 m thick,
    /// its top 8 m up, over open ground lets it slide off to the ground (live,
    /// 2026-11-24: drop zone 7 put bots on a leaning tree trunk 7 m up, where they
    /// stayed), while the upper floor of a two-storey building holds it.
    /// </summary>
    [Fact]
    public void A_parachutist_slides_off_a_leaning_pole_but_lands_on_an_upper_floor()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        Quad(new(0, 0, 0), new(40, 0, 0), new(40, 40, 0), new(0, 40, 0));
        // A leaning pole: a 0.4 m square section from (10, 10) on the ground to (14, 10) 8 m up.
        Vector3[] foot = [new(9.8f, 9.8f, 0), new(10.2f, 9.8f, 0), new(10.2f, 10.2f, 0), new(9.8f, 10.2f, 0)];
        Vector3 lean = new(4, 0, 8);
        for (int k = 0; k < 4; k++)
            Quad(foot[k], foot[(k + 1) % 4], foot[(k + 1) % 4] + lean, foot[k] + lean);
        Quad(foot[0] + lean, foot[1] + lean, foot[2] + lean, foot[3] + lean);
        TriangleMesh mesh = new([.. v], [.. t]);
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        nav.KeepReachable([new Vector3(30, 30, 0)]);
        GridMap map = new GridMap("pole", 4, 4, 10f, new byte[16], [], mesh: mesh).WithNav(nav);

        Vector3 dropZone = new(12, 10, 40);
        Assert.InRange(40f - mesh.Raycast(dropZone, -Vector3.UnitZ, 400f), 3f, 5f); // the pole is the first thing under it
        Assert.True(map.LandingUnder(dropZone, out float height, out long polygon));
        Assert.InRange(height, -0.3f, 0.3f);
        Assert.NotEqual(0, polygon);

        GridMap building = new GridMap("two-storeys", 4, 4, 10f, new byte[16], [], mesh: TwoStoreys()).WithNav(TwoStoreysNav());
        Assert.True(building.LandingUnder(new Vector3(20, 20, 40), out float upper, out long upperPolygon));
        Assert.InRange(upper, 3.7f, 4.3f);
        Assert.NotEqual(0, upperPolygon);
    }

    /// <summary>
    /// A route read back from a flow field (2026-12-03: each objective's
    /// approaches, one walk outward from it instead of a search from every
    /// enemy spawn group) goes where a searched route goes, about as far,
    /// by floor: up the ramp to the upper floor, never onto the roof nobody
    /// can reach, and on a plain grid round a wall.
    /// </summary>
    [Fact]
    public void A_route_read_back_from_a_flow_field_matches_a_searched_one()
    {
        NavMap nav = TwoStoreysNav();
        GridMap map = new("two-storeys", 40, 40, 1f, new byte[40 * 40], [], mesh: TwoStoreys(), nav: nav);
        Vector3 start = new(5, 5, 0), upstairs = new(20, 20, 4);
        FlowField field = map.BuildFlowField(upstairs);
        List<Vector3> searched = [], read = [];
        Assert.True(map.FindPath(start, upstairs, searched, 40000, TestContext.Current.CancellationToken));
        Assert.True(field.Route(start, read));
        Assert.InRange(Vector3.Distance(read[^1], searched[^1]), 0f, 0.5f);
        Assert.InRange(read[^1].Z, 3.7f, 4.3f);
        static float Length(Vector3 from, List<Vector3> r)
        {
            float l = 0;
            foreach (Vector3 c in r)
            {
                l += Vector3.Distance(from, c);
                from = c;
            }
            return l;
        }
        Assert.InRange(Length(start, read) / Length(start, searched), 0.9f, 1.1f);
        Assert.False(field.Route(new Vector3(5, 33, 6), read), "the roof nobody reaches has no route");
        Assert.Empty(read);

        // The grid alone: a wall across the middle with a gap at its north end.
        byte[] blocked = new byte[30 * 30];
        for (int y = 0; y < 25; y++)
            blocked[y * 30 + 15] = 1;
        GridMap grid = new("wall", 30, 30, 1f, blocked, []);
        Vector3 west = new(5.5f, 5.5f, 0), east = new(25.5f, 5.5f, 0);
        Assert.True(grid.FindPath(west, east, searched, 40000, TestContext.Current.CancellationToken));
        Assert.True(grid.BuildFlowField(east).Route(west, read));
        Assert.Equal(new Vector2(east.X, east.Y), new Vector2(read[^1].X, read[^1].Y));
        Assert.Contains(read, c => c.Y >= 24f); // round the wall's end, not through it
        Assert.InRange(Length(west, read) / Length(west, searched), 0.95f, 1.05f);
    }

    private static NavMap TwoStoreysNav()
    {
        NavMap nav = NavMeshBuild.Build(TwoStoreys(), NavMeshBuild.Default, out _);
        nav.KeepReachable([new Vector3(5, 5, 0)]);
        return nav;
    }

    [Fact]
    public void A_package_with_a_navigation_mesh_is_version_4_with_point_heights_and_one_without_stays_version_2()
    {
        TriangleMesh mesh = TwoStoreys();
        GridMap grid = new("two-storeys", 4, 4, 10f, new byte[16], [], mesh: mesh);
        byte[] plain = grid.Serialize();
        Assert.Equal(2, BitConverter.ToInt32(plain, 4));

        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        nav.KeepReachable([new Vector3(5, 5, 0)]);
        GridMap withNav = grid.WithNav(nav, [new MapPoint(MapPointKind.Vantage, 255, 0, new Vector2(20, 20), 2f, 4f)]);
        byte[] bytes = withNav.Serialize();
        Assert.Equal(4, BitConverter.ToInt32(bytes, 4));
        Assert.NotEqual(grid.Hash(), withNav.Hash());

        GridMap read = GridMap.Deserialize(bytes);
        Assert.NotNull(read.Nav);
        Assert.Equal(4f, read.PointAt(Assert.Single(read.PointsOf(MapPointKind.Vantage))).Z); // an upstairs camp spot keeps its floor
        Assert.Equal(NavMeshBuild.Default, read.Nav!.BuiltFor);
        Assert.Equal(nav.WalkLength(new Vector3(5, 5, 0), new Vector3(20, 20, 4)), read.Nav.WalkLength(new Vector3(5, 5, 0), new Vector3(20, 20, 4)), 2);
        Assert.True(float.IsPositiveInfinity(read.Nav.WalkLength(new Vector3(5, 5, 0), new Vector3(5, 33, 6))), "switched-off floors stay off");
        Assert.Equal(grid.Hash(), GridMap.Deserialize(plain).Hash());
    }

    /// <summary>
    /// The brain on the mesh: a bot starting on the ground walks
    /// up the ramp to an uplink on the upper floor, right over where it
    /// started, and hacks it. On the grid that floor does not exist.
    /// </summary>
    [Fact]
    public void A_bot_climbs_to_an_objective_on_the_upper_floor_and_works_it()
    {
        TriangleMesh mesh = TwoStoreys();
        List<MapSeed> seeds = [new(new Vector3(5, 5, 0.5f), 0, 0), new(new Vector3(35, 35, 0.5f), 1, 1)];
        GridMap grid = MeshMapBuilder.Build("two-storeys", mesh, seeds, new MeshMapOptions { PlayRadius = 0, InterestPoints = 4, VantagePoints = 0 }, out _);
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        nav.KeepReachable(seeds.Select(s => s.Position));
        GridMap map = grid.WithNav(nav);

        string file = Path.Combine(Path.GetTempPath(), $"bb-upstairs-{Environment.ProcessId}.json");
        File.WriteAllText(file, """
            { "objectives": [ { "id": 0, "name": "A", "x": 20, "y": 20, "z": 5, "radius": 2.5, "owner": 1, "work": 3, "hold": 5, "undo": 3 } ] }
            """);
        Simulation sim = new(map, 5) { Interacts = new InteractObjectives(file) };
        File.Delete(file);
        sim.AddPlayer(PlayerKind.Bot, 0);
        World world = new(1, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true });
        world.AddAgent(0, 0);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        float highest = float.NegativeInfinity;
        for (int t = 0; t < 60 * Simulation.TickHz && sim.Interacts!.Claims == 0; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            highest = MathF.Max(highest, sim.Players[0].Z);
        }
        Assert.True(highest > 3.5f, $"the bot never went upstairs (highest {highest:F1} m)");
        Assert.True(sim.Interacts!.Claims > 0, sim.Interacts.Summary());
        Assert.Equal(0, world.Stats.Faults);
    }

    [Fact]
    public void WalkOnMesh_ignores_jump_and_upward_links_and_drops_vertically_from_ledges()
    {
        // High platform (z = 4) dropping onto ground (z = 0) at y = 12, jumping across a 2 m gap at y = 5,
        // plus an upward launch-style off-mesh link from ground (z = 0) up to a high platform (z = 6).
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Slab(float x0, float y0, float x1, float y1, float z)
        {
            Quad(new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z));
            Quad(new(x0, y0, z - 0.2f), new(x1, y0, z - 0.2f), new(x1, y1, z - 0.2f), new(x0, y1, z - 0.2f));
        }
        Quad(new(0, 0, 0), new(40, 0, 0), new(40, 20, 0), new(0, 20, 0));
        Slab(2, 2, 10, 16, 3.5f); // main high platform: jump edge at y=5, drop edge at y=12
        Slab(11, 2, 18, 8, 3.5f); // jump target across 1 m gap at y=5
        Slab(28, 8, 34, 16, 6f);  // higher platform (upward link target)
        TriangleMesh mesh = new([.. v], [.. t]);

        (Vector3 From, Vector3 To)[] links =
        [
            (new(9.5f, 12f, 3.5f), new(11.2f, 12f, 0f)), // downward ledge drop
            (new(25.5f, 12f, 0f), new(28.5f, 12f, 6f)),  // upward off-mesh link (DropArea going up)
        ];
        NavMap nav;
        NavMeshBuild.Jump = new NavMeshBuild.JumpSpec(SpeedUp: 5f, Gravity: 9.81f, AirAccel: 14f, AirMax: 6.5f);
        try
        {
            nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, links, out _);
        }
        finally
        {
            NavMeshBuild.Jump = null;
        }
        nav.KeepReachable([new(5f, 12f, 3.5f), new(15f, 5f, 3.5f), new(25f, 12f, 0f), new(30f, 12f, 6f)]);
        Assert.NotEmpty(nav.Links(NavMap.JumpArea));

        FootBodyMotor motor = new(new FootMotorConfig());

        // 1. Walking into a JumpArea link must not teleport across the gap.
        Vector2 jumpPos = new(9.5f, 5f), jumpVel = new(4f, 0f);
        float jumpH = 3.5f, jumpFall = 0f;
        Assert.True(nav.Floor(new(jumpPos, jumpH), out long jumpPoly, out Vector3 jumpFloor));
        jumpH = jumpFloor.Z;
        for (int i = 0; i < 15; i++)
            motor.WalkOnMesh(nav, ref jumpPos, ref jumpVel, ref jumpH, ref jumpFall, ref jumpPoly, jumpPos + new Vector2(4f, 0f) * (1f / 30f), 1f / 30f);
        Assert.True(jumpPos.X < 11.5f, $"teleported across JumpArea link to X={jumpPos.X:F2}");

        // 2. Walking into an upward off-mesh link must not snap upward.
        Vector2 upPos = new(25.2f, 12f), upVel = new(4f, 0f);
        float upH = 0f, upFall = 0f;
        Assert.True(nav.Floor(new(upPos, upH), out long upPoly, out Vector3 upFloor));
        upH = upFloor.Z;
        for (int i = 0; i < 15; i++)
            motor.WalkOnMesh(nav, ref upPos, ref upVel, ref upH, ref upFall, ref upPoly, upPos + new Vector2(4f, 0f) * (1f / 30f), 1f / 30f);
        Assert.InRange(upH, -0.3f, 0.3f);

        // 3. Stepping off a 3.5 m drop must descend straight onto the landing without steering sideways mid-air.
        Vector2 dropPos = new(9.2f, 12f), dropVel = new(4f, 0f);
        float dropH = 3.5f, dropFall = 0f;
        Assert.True(nav.Floor(new(dropPos, dropH), out long dropPoly, out Vector3 dropFloor));
        dropH = dropFloor.Z;
        Vector2? landingSpot = null;
        for (int i = 0; i < 45; i++)
        {
            Vector2 sideTarget = dropPos + new Vector2(0f, 4f) * (1f / 30f);
            if (landingSpot is null)
                sideTarget = dropPos + new Vector2(4f, 0f) * (1f / 30f);
            motor.WalkOnMesh(nav, ref dropPos, ref dropVel, ref dropH, ref dropFall, ref dropPoly, sideTarget, 1f / 30f);
            if (landingSpot is null && dropFall > 0f)
                landingSpot = dropPos;
            if (landingSpot is { } spot && dropFall > 0f && dropH > motor.Config.StepUpHeight + 0.1f)
            {
                Assert.Equal(spot.X, dropPos.X, 3);
                Assert.Equal(spot.Y, dropPos.Y, 3);
            }
        }
        Assert.NotNull(landingSpot);
        Assert.InRange(dropH, -0.3f, 0.3f);
    }
}
