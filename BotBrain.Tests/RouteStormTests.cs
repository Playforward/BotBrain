using System.Numerics;
using BotBrain.Core;
using BotBrain.MapTool;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The 2026-12-21 simulation round's route storms and wedges
/// (iteration/sims/round2-2026-12-21/FINDINGS.md): bots cut off from where they
/// were sent stop asking for routes, and vehicle routes go round solid things
/// the walkers' mesh crosses.
/// </summary>
public sealed class RouteStormTests
{
    /// <summary>Two flat islands 20 m apart, no way across: [0..60] and [80..140] by [0..60].</summary>
    private static GridMap TwoIslands()
    {
        TriangleMesh mesh = new(
            [
                new(0, 0, 0), new(60, 0, 0), new(60, 60, 0), new(0, 60, 0),
                new(80, 0, 0), new(140, 0, 0), new(140, 60, 0), new(80, 60, 0),
            ],
            [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7]);
        GridMap map = MeshMapBuilder.Build("islands", mesh,
            [new MapSeed(new(30, 30, 0.5f), 0, 1), new MapSeed(new(110, 30, 0.5f), 1, 1)],
            new MeshMapOptions { CellSize = 2f }, out _);
        return map.WithNav(NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _));
    }

    [Fact]
    public void Bots_cut_off_from_their_objectives_stop_asking_for_routes_to_them()
    {
        GridMap map = TwoIslands();
        Simulation sim = new(map, 7);
        // Team 0 on the west island, sent to take objectives on the east one it cannot walk to.
        for (int i = 0; i < 6; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20 + 4 * i, 30), 0);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 7 });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        world.SetObjectives(new ObjectivesMessage
        {
            Objectives =
            [
                new ObjectiveInfo { Id = 0, Primitive = "interact", X = 100, Y = 20, Z = 0, Radius = 3, OwnerTeam = 1 },
                new ObjectiveInfo { Id = 1, Primitive = "interact", X = 120, Y = 40, Z = 0, Radius = 3, OwnerTeam = 1 },
            ],
        });
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < 60 * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        BrainStats stats = world.Stats;
        world.Close();
        // Before the backoff such a side asked every tick it could (the budget, 2 a tick: up to 3,600 in a
        // minute); now each bot asks a few times, waits longer after each failure, and the objective's own
        // field (no walk from here) answers the rest without a search.
        Assert.True(stats.PathFailures < 120, $"cut-off bots kept searching: {stats.PathFailures} failed of {stats.PathRequests}");
        Assert.True(stats.RouteHeldBack + stats.RouteNoWalk > 0, "the backoff or the field check should have answered some asks");
    }

    [Fact]
    public void A_vehicle_route_goes_round_a_fence_the_walkers_mesh_crosses()
    {
        // A floor 100 by 40 m and a fence across it at x = 50 from y = -1 to 30, 2 m high: solid in the level,
        // but the walkers' mesh is built without it (as Valor's base fence, which the mesh crossed).
        Vector3[] floor = [new(0, 0, 0), new(100, 0, 0), new(100, 40, 0), new(0, 40, 0)];
        TriangleMesh bare = new(floor, [0, 1, 2, 0, 2, 3]);
        TriangleMesh fenced = new([.. floor, new(50, -1, 0), new(50, 30, 0), new(50, 30, 2), new(50, -1, 2)],
            [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7]);
        GridMap map = MeshMapBuilder.Build("fence", fenced, [new MapSeed(new(20, 10, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _)
            .WithNav(NavMeshBuild.Build(bare, NavMeshBuild.Default, out _));
        NavMap nav = map.Nav!;
        Vector3 from = new(20, 10, 0), to = new(80, 10, 0);
        CancellationToken ct = TestContext.Current.CancellationToken;

        List<Vector3> straight = [];
        Assert.True(nav.VehicleRoute(from, to, 1.5f, straight, ct));
        Assert.DoesNotContain(straight, c => c.Y > 25f); // the mesh alone goes straight through the fence

        List<Vector3> route = [];
        List<Vector3> solid = [];
        Assert.True(map.VehicleRoute(from, to, 1.5f, route, ct, null, solid: solid));
        Assert.NotEmpty(solid);
        // Round the fence's end, through the gap north of y = 30.
        Assert.Contains(route, c => c.X is > 44 and < 56 && c.Y > 29f);
    }

    /// <summary>A flat floor 100 by 40 m with an 8 by 8 m platform in the middle, its top <paramref name="top"/> over the floor (no floor under it).</summary>
    private static World WorldWithPlatform(float top)
    {
        TriangleMesh mesh = new(
            [
                new(0, 0, 0), new(46, 0, 0), new(46, 40, 0), new(0, 40, 0),
                new(54, 0, 0), new(100, 0, 0), new(100, 40, 0), new(54, 40, 0),
                new(46, 16, top), new(54, 16, top), new(54, 24, top), new(46, 24, top),
            ],
            [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7, 8, 9, 10, 8, 10, 11]);
        GridMap map = MeshMapBuilder.Build("platform", mesh, [new MapSeed(new(20, 20, 0.5f), 0, 1), new MapSeed(new(50, 20, top + 0.5f), 0, 1)],
            new MeshMapOptions { CellSize = 2f }, out _).WithNav(NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _));
        Simulation sim = new(map, 3);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { Seed = 3 });
        world.SetObjectives(new ObjectivesMessage
        {
            Objectives = [new ObjectiveInfo { Id = 0, Primitive = "interact", X = 50, Y = 20, Z = 0, Radius = 2.5f, OwnerTeam = 1 }],
        });
        return world;
    }

    [Fact]
    public void An_objective_whose_floor_lies_a_little_above_it_is_workable()
    {
        World world = WorldWithPlatform(0.4f);
        world.Close();
        Assert.Contains("objective 0 at (50, 20, 0): workable", world.SiteReport);
    }

    [Fact]
    public void The_top_of_a_crate_is_not_where_an_objective_is_worked()
    {
        World world = WorldWithPlatform(1.4f);
        world.Close();
        Assert.Contains("objective 0 at (50, 20, 0): NOT workable", world.SiteReport);
    }
}
