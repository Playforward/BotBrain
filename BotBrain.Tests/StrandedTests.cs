using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Nobody comes down by parachute where nothing leads on, and nobody is left standing there (GridMap.OpenLanding, ShooterModule.Stranded.cs).</summary>
public sealed class StrandedTests
{
    private const float RoofZ = 5f;

    /// <summary>A flat floor 100 by 60 m with a building on it, 20 by 20 m about (50, 30): a roof at 5 m, no way up, open below on two sides. With walls round the roof, no way off it either.</summary>
    private static GridMap Building(bool walls)
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Wall(float x0, float y0, float x1, float y1, float z0, float z1) => Quad(new(x0, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y0, z1));
        Quad(new(0, 0, 0), new(100, 0, 0), new(100, 60, 0), new(0, 60, 0));
        Quad(new(40, 20, RoofZ), new(60, 20, RoofZ), new(60, 40, RoofZ), new(40, 40, RoofZ));
        Wall(40, 20, 40, 40, 0, RoofZ);
        Wall(60, 20, 60, 40, 0, RoofZ);
        if (walls)
        {
            Wall(40, 20, 40, 40, RoofZ, RoofZ + 4);
            Wall(60, 20, 60, 40, RoofZ, RoofZ + 4);
            Wall(40, 20, 60, 20, RoofZ, RoofZ + 4);
            Wall(40, 40, 60, 40, RoofZ, RoofZ + 4);
        }
        TriangleMesh mesh = new([.. v], [.. t]);
        MapSeed[] spawns = [new(new(10, 30, 0.5f), 0, 1), new(new(90, 30, 0.5f), 1, 1)];
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        nav.KeepReachable(spawns.Select(s => s.Position));
        return MeshMapBuilder.Build("roof", mesh, spawns, new MeshMapOptions { CellSize = 1f }, out _).WithNav(nav);
    }

    [Fact]
    public void A_roof_with_no_way_off_and_a_room_below_one_are_no_place_to_land()
    {
        GridMap map = Building(walls: false);
        Assert.False(map.OpenLanding(new Vector3(50, 30, 40), out _, out _, out float surface));
        Assert.InRange(surface, RoofZ - 0.1f, RoofZ + 0.1f);
        Assert.True(map.OpenLanding(new Vector3(25, 30, 40), out Vector3 ground, out long polygon));
        Assert.True(polygon != 0 && MathF.Abs(ground.Z) < 0.3f);
        Assert.True(map.NearestOpenLanding(new Vector3(50, 30, 40), 60f, new Vector2(1, 0), null, out Vector3 near, out _));
        Assert.True(near.X > 60f && MathF.Abs(near.Z) < 0.3f, $"on the way it moves already: {near}");
        // Under the roof is floor one can walk; from above it is not in the open.
        Assert.True(map.Nav!.PolygonAt(new Vector3(50, 30, 0), out _, out _), "the room is on the mesh");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    public void A_parachute_over_a_roof_comes_down_beside_it(float stick)
    {
        GridMap map = Building(walls: false);
        FootBodyMotor motor = new(new FootMotorConfig());
        for (int k = 0; k < 16; k++)
        {
            Vector2 at = new(43 + k, 30), v = default;
            float z = 60;
            Assert.True(map.LandingUnder(new Vector3(at, z), out float land, out long polygon));
            int ticks = 0;
            while (!motor.StepParachute(map, ref at, ref v, ref z, ref land, ref polygon, 0f, stick * 0.3f, k * MathF.Tau / 16, 1f / 30, glideByDefault: false))
                Assert.True(++ticks < 1800, $"never down: {at}, {z}");
            Assert.True(polygon != 0 && MathF.Abs(z) < 0.3f && (at.X is < 40 or > 60 || at.Y is < 20 or > 40), $"way {k}: {at}, {z}");
        }
    }

    private static (float DownAt, World World, Simulation Sim) OnTheRoof(bool walls, bool rescue, float seconds)
    {
        Simulation sim = new(Building(walls), 7) { ExtendedVerbs = true };
        SimPlayer p = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 30), 0);
        Manifest manifest = sim.BuildManifest();
        TuningProfile tuning = new();
        tuning.Navigation.StrandedRescue = rescue;
        World world = new(1, manifest, sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5, Tuning = tuning });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 85, Y = 30, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }] });
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        float down = -1;
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            if (t == 30)
                (p.Position, p.Z, p.Polygon, p.Velocity) = (new Vector2(47, 30), RoofZ, 0, default);
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            if (t > 31 && down < 0 && p.Alive && p.Z < 0.5f)
                down = (t - 30f) / Simulation.TickHz;
        }
        return (down, world, sim);
    }

    /// <summary>
    /// A shut gate closes every whole piece of floor it touches, so the ground beside it may have no route left though
    /// nothing solid is in the way (live, 2026-12-27: a minute each, 0.8 and 1.5 m from floor that had one).
    /// </summary>
    [Fact]
    public void A_bot_whose_floor_a_gate_cut_off_walks_clear_of_it()
    {
        static float Clear(bool rescue)
        {
            Simulation sim = new(Building(walls: false), 7);
            SimPlayer p = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 30), 0);
            TuningProfile tuning = new();
            tuning.Navigation.StrandedRescue = rescue;
            Vector2 at = p.Position;
            Manifest manifest = sim.BuildManifest();
            manifest.Space.Barriers = [new BarrierSpec { Id = 1, X = at.X, Y = at.Y, Z = p.Z, HalfX = 4f, HalfY = 4f, HalfZ = 2f, InitiallyBlocked = true }];
            World world = new(1, manifest, sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5, Tuning = tuning });
            foreach (SeatInfo s in sim.BuildSeats().Slots)
                world.AddAgent(s.Slot, s.Team);
            world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 85, Y = 30, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }] });
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            for (int t = 0; t < 40 * Simulation.TickHz; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);
                if (Vector2.Distance(p.Position, at) > 9f)
                    return t / (float)Simulation.TickHz;
            }
            return -1;
        }
        float before = Clear(rescue: false), after = Clear(rescue: true);
        Assert.True(after is > 0 and < 20 && before < 0, $"clear of it after {before:F1} s without the rescue, {after:F1} s with it");
    }

    [Fact]
    public void A_bot_on_a_roof_gets_down_by_itself()
    {
        (float before, _, _) = OnTheRoof(walls: false, rescue: false, 25);
        Assert.True(before < 0, $"without the rescue it stands there: down after {before} s");
        (float down, World world, Simulation sim) = OnTheRoof(walls: false, rescue: true, 25);
        Assert.InRange(down, 3f, 13f);
        Assert.Equal(1, world.Stats.StrandedEscapes);
        Assert.Equal(0, sim.GaveUpStanding);
    }

    [Fact]
    public void A_bot_with_no_way_off_gives_up_and_comes_back_in()
    {
        (float down, World world, Simulation sim) = OnTheRoof(walls: true, rescue: true, 40);
        Assert.InRange(down, 14f, 30f);
        Assert.Equal(1, sim.GaveUpStanding);
        Assert.Equal(1, world.Stats.StrandedRedeploys);
    }
}
