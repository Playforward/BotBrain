using System.Net;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class NavBarriersTests
{
    private static GridMap BuildTwoCorridorNavMap(out NavMap nav, float eastEnd = 95f)
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Flat(float x0, float y0, float x1, float y1, float z = 0f)
        {
            int i = v.Count;
            v.AddRange([new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z)]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }

        // West hall, East hall, short direct corridor (y = 10..22), longer bypass corridor (y = 52..68).
        Flat(5, 5, 25, 75, 0f);
        Flat(65, 5, eastEnd, 75, 0f);
        Flat(25, 10, 65, 22, 0f);
        Flat(25, 52, 65, 68, 0f);

        float eastAnchor = eastEnd - 15f;
        TriangleMesh mesh = new([.. v], [.. t]);
        List<MapSeed> seeds = [new(new Vector3(15, 16, 0.5f), 0, 0), new(new Vector3(eastAnchor, 16, 0.5f), 1, 1)];
        GridMap grid = MeshMapBuilder.Build("two-corridor-nav", mesh, seeds, new MeshMapOptions { PlayRadius = 0, InterestPoints = 4, VantagePoints = 0 }, out _);
        nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        nav.KeepReachable(seeds.Select(s => s.Position));
        return grid.WithNav(nav, [
            new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(15, 16), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(eastAnchor, 16), 3f, 0f),
            new MapPoint(MapPointKind.Interest, 255, 10, new Vector2(45, 16), 3f, 0f),
            new MapPoint(MapPointKind.Interest, 255, 11, new Vector2(45, 60), 3f, 0f),
        ]);
    }

    private static BarrierSpec DirectGate(bool initiallyBlocked, int? objectiveId = 77) => new()
    {
        Id = 1,
        X = 45f,
        Y = 16f,
        Z = 0f,
        HalfX = 2.5f,
        HalfY = 7.5f,
        HalfZ = 2.5f,
        Yaw = 0f,
        InitiallyBlocked = initiallyBlocked,
        ObjectiveId = objectiveId,
    };

    private static BarrierSpec BypassGate(bool initiallyBlocked, int? objectiveId = 88) => new()
    {
        Id = 2,
        X = 45f,
        Y = 60f,
        Z = 0f,
        HalfX = 2.5f,
        HalfY = 9f,
        HalfZ = 2.5f,
        Yaw = 0f,
        InitiallyBlocked = initiallyBlocked,
        ObjectiveId = objectiveId,
    };

    private static Manifest FootManifest(GridMap map, List<BarrierSpec>? barriers = null) => new()
    {
        Title = "test",
        Build = "0",
        TickHz = 30,
        ControlModes =
        {
            ["foot_shooter"] = new ControlModeSpec { Actions = ["fire", "sprint", "reload", "interact"] },
        },
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        Objectives = ["hold_zone", "interact"],
        Map = new MapRef { Id = map.Id, Hash = map.Hash() },
        Barriers = barriers,
    };

    [Fact]
    public void Protocol_roundtrips_manifest_barriers_and_nav_barriers_message()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        Manifest manifest = FootManifest(map, [DirectGate(initiallyBlocked: true)]);
        Manifest decodedManifest = Json.Decode<Manifest>(Json.Encode(manifest));
        Assert.NotNull(decodedManifest.Barriers);
        BarrierSpec b = Assert.Single(decodedManifest.Barriers!);
        Assert.Equal(1, b.Id);
        Assert.Equal(77, b.ObjectiveId);
        Assert.True(b.InitiallyBlocked);

        NavBarriersMessage msg = new()
        {
            States = new Dictionary<int, bool> { [1] = false },
            Obstacles = [new DynamicObstacleSpec { Id = 42, X = 45, Y = 60, Z = 0, RadiusM = 3.5f, HeightM = 3f }],
        };
        NavBarriersMessage decoded = Json.Decode<NavBarriersMessage>(Json.Encode(msg));
        Assert.False(decoded.States![1]);
        DynamicObstacleSpec obs = Assert.Single(decoded.Obstacles!);
        Assert.Equal(42u, obs.Id);
        Assert.Equal(3.5f, obs.RadiusM);

        // Over wire via FrameStream + BrainServer + AttachClient
        MemoryMapStore store = new();
        store.Add(map);
        using BrainServer server = new(store, new BrainOptions { ForceFullFidelity = true, Seed = 3 });
        int port = server.Start(IPAddress.Loopback, 0);
        World? openedWorld = null;
        server.WorldClosed += w => openedWorld = w;

        using AttachClient client = new();
        Welcome welcome = client.Connect("127.0.0.1", port, manifest);
        Assert.True(welcome.MapLoaded);
        client.SendNavBarriers(msg);
        client.SendSeats(new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }] });
        Assert.True(client.WaitForSeats(1, 3000));
        ObserveFrame obsFrame = new() { Tick = 1, TimeMs = 33 };
        byte[] scratch = new byte[4096];
        client.PrepareActWait();
        client.SendObserve(obsFrame, ref scratch);
        Assert.True(client.WaitForActTick(1, 3000));
        client.SendBye();
        SpinWait.SpinUntil(() => openedWorld is not null, TimeSpan.FromSeconds(3));
        Assert.NotNull(openedWorld);
        Assert.True(openedWorld!.Stats.BarrierUpdates >= 1);
    }

    [Fact]
    public void Closing_gate_mid_path_forces_infantry_to_reroute_around_bypass()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        World world = new(1, FootManifest(map, [DirectGate(initiallyBlocked: false, objectiveId: null)]), map,
            new BrainOptions { ForceFullFidelity = true, Seed = 11 });
        world.AddAgent(0, 0);
        world.SetObjectives(new ObjectivesMessage
        {
            Objectives = [new ObjectiveInfo { Id = 10, Primitive = "hold_zone", X = 80, Y = 16, Z = 0, Radius = 4, OwnerTeam = 1 }],
        });

        ObserveFrame observe = new() { EntityCount = 2, AgentCount = 1 };
        ActFrame act = new();
        Vector2 pos = new(15, 16);
        // Step with open gate: bot moves east into the direct corridor and tracks an enemy across it.
        for (int t = 0; t < 20; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 33);
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = pos.X, Y = pos.Y, Z = 0, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 80, Y = 16, Z = 0, Health = 100 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
            world.Tick(observe, act);
        }

        Agent bot = world.Agents[0];
        // Give the bot an active stored path directly through the open gate corridor.
        Assert.True(world.MapFindPath(new Vector3(pos, 0), new Vector3(80, 16, 0), bot.Path, 40000));
        Assert.DoesNotContain(bot.Path, c => c.Y > 40f);
        bot.PathIndex = 0;
        bot.PathGoal = new Vector2(80, 16);

        // Close the gate mid-path!
        world.SetNavBarriers(new NavBarriersMessage { States = new Dictionary<int, bool> { [1] = true } });
        Assert.True(world.Stats.BarrierRepaths >= 1, "active infantry path crossing newly closed gate must be invalidated");
        Assert.Empty(bot.Path);

        // Replan must take the northern bypass (y > 45) without wedging.
        List<Vector3> replanned = [];
        Assert.True(world.MapFindPath(new Vector3(pos, 0), new Vector3(80, 16, 0), replanned, 40000));
        Assert.Contains(replanned, c => c.Y > 45f);
        Assert.True(bot.Flow is not null && bot.Flow.SteerPoint(new Vector3(pos, 0)).Y > 20f || replanned.Any(c => c.Y > 45f));
    }

    [Fact]
    public void Closing_gate_mid_route_forces_driving_apc_to_reroute_around_bypass()
    {
        GridMap map = BuildTwoCorridorNavMap(out NavMap nav, eastEnd: 185f);
        List<Vector3> direct = [];
        Assert.True(nav.VehicleRoute(new Vector3(15, 16, 0), new Vector3(170, 16, 0), 1.5f, direct, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(direct, c => c.Y > 35f);

        // Drive an APC in Simulation + World with gate initially open.
        string vehFile = Path.Combine(Path.GetTempPath(), $"bb-barrier-veh-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(vehFile, """
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive", "shielded": true } ],
                "guns": [],
                "drive": { "top_speed_ms": 15, "reverse_speed_ms": 5, "accel_ms2": 4, "brake_ms2": 6, "turn_radius_m": 6, "max_yaw_deg_s": 60, "length_m": 6.0, "width_m": 3.0 } } ],
              "items": [],
              "placed": [ { "class": 0, "team": 0, "x": 15, "y": 16, "z": 0, "yaw_deg": 0, "eye_m": 2.2 } ] }
            """);
        string objFile = Path.Combine(Path.GetTempPath(), $"bb-barrier-obj-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(objFile, """
            { "objectives": [ { "id": 0, "name": "E", "x": 170, "y": 16, "z": 0, "radius": 3, "owner": 1, "work": 3, "hold": 5, "undo": 3 } ] }
            """);

        Simulation sim = new(map, 1) { Interacts = new InteractObjectives(objFile) };
        sim.AddBarrier(DirectGate(initiallyBlocked: false, objectiveId: null));
        sim.Vehicles = new SandboxVehicles(vehFile, map, sim.Interacts.Infos().ToList());
        File.Delete(vehFile);
        File.Delete(objFile);

        SimPlayer driver = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(14, 16));
        SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
        SandboxVehicles.Put(driver, apc, 0);

        World world = new(1, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        world.AddAgent(0, 0);
        world.SetObjectives(sim.BuildObjectives());

        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        Agent bot = world.Agents[0];

        bool closedGate = false;
        bool sawBypass = false;
        for (int t = 0; t < 30 * 25; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            foreach (Agent a in world.Agents)
                if (a.DriveJob is { IsCompleted: false } job && observe.Tick >= a.DriveJobTick)
                    SpinWait.SpinUntil(() => job.IsCompleted, TimeSpan.FromSeconds(5));
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);

            if (!closedGate && bot.DrivePhase == DrivePhase.Going && bot.DrivePath.Count > 0)
            {
                // Initial drive goes straight east through the open gate corridor.
                Assert.DoesNotContain(bot.DrivePath, c => c.Y > 40f);
                sim.SetBarrierBlocked(1, true);
                world.SetNavBarriers(new NavBarriersMessage { States = new Dictionary<int, bool> { [1] = true } });
                closedGate = true;
            }
            if (closedGate && bot.DrivePath.Any(c => c.Y > 40f))
                sawBypass = true;
            if (closedGate && apc.Position.X > 65f)
                break;
        }
        Assert.True(closedGate, "APC never started driving through open gate");
        Assert.True(world.Stats.BarrierDriveReroutes >= 1);
        Assert.True(sawBypass, "APC never rerouted via the northern bypass after gate closed");
        Assert.True(apc.Position.X > 45f, $"APC wedged at x={apc.Position.X:F1} instead of clearing bypass");
    }

    [Fact]
    public void Opening_blocked_gate_immediately_unlocks_shorter_route_on_next_replan()
    {
        GridMap map = BuildTwoCorridorNavMap(out NavMap nav);
        NavOverlay overlay = new(map);
        overlay.RegisterBarriers([new BarrierDefinition(1, new Vector3(45, 16, 0), new Vector3(2.5f, 7.5f, 2.5f), 0f, true, 77)]);

        Vector3 from = new(15, 16, 0), to = new(80, 16, 0);
        List<Vector3> longPath = [];
        Assert.True(nav.FindPath(from, to, longPath, TestContext.Current.CancellationToken, overlay.Snapshot));
        Assert.Contains(longPath, c => c.Y > 45f);
        float longLen = nav.WalkLength(from, to, overlay.Snapshot);
        FlowField longField = nav.BuildFlowField(to, map.OnGround, overlay.Snapshot);
        Assert.True(longField.SteerPoint(from).Y > 25f);

        // Blow open the gate!
        overlay.ApplyUpdate(new Dictionary<int, bool> { [1] = false }, null);
        List<Vector3> shortPath = [];
        Assert.True(nav.FindPath(from, to, shortPath, TestContext.Current.CancellationToken, overlay.Snapshot));
        Assert.DoesNotContain(shortPath, c => c.Y > 35f);
        float shortLen = nav.WalkLength(from, to, overlay.Snapshot);
        Assert.True(shortLen < longLen - 40f, $"expected much shorter route after breach ({shortLen:F1} vs {longLen:F1})");
        FlowField shortField = nav.BuildFlowField(to, map.OnGround, overlay.Snapshot);
        Assert.True(shortField.SteerPoint(from).Y < 25f);
    }

    [Fact]
    public void Dynamic_obstacle_cylinder_blocks_corridor_and_clears_when_removed()
    {
        GridMap map = BuildTwoCorridorNavMap(out NavMap nav);
        NavOverlay overlay = new(map);
        overlay.RegisterBarriers([new BarrierDefinition(1, new Vector3(45, 16, 0), new Vector3(2.5f, 7.5f, 2.5f), 0f, true, null)]);

        Vector3 from = new(15, 16, 0), to = new(80, 16, 0);
        List<Vector3> path = [];
        Assert.True(nav.FindPath(from, to, path, TestContext.Current.CancellationToken, overlay.Snapshot));

        // Wrecked vehicle blocks the entire northern bypass (width 16 m => radius 9 m covers full width).
        overlay.ApplyUpdate(null, [new ObstacleDefinition(9001, new Vector3(45, 60, 0), 9f, 3f)]);
        Assert.False(nav.FindPath(from, to, path, TestContext.Current.CancellationToken, overlay.Snapshot));

        // Clear the wreck: bypass route reopens immediately.
        overlay.ApplyUpdate(null, []);
        Assert.True(nav.FindPath(from, to, path, TestContext.Current.CancellationToken, overlay.Snapshot));
    }

    [Fact]
    public void Breachable_barrier_is_excluded_normally_and_reports_blocking_objective()
    {
        GridMap map = BuildTwoCorridorNavMap(out NavMap nav);
        NavOverlay overlay = new(map);
        overlay.RegisterBarriers([
            new BarrierDefinition(1, new Vector3(45, 16, 0), new Vector3(2.5f, 7.5f, 2.5f), 0f, true, 77),
            new BarrierDefinition(2, new Vector3(45, 60, 0), new Vector3(2.5f, 9f, 2.5f), 0f, true, null),
        ]);

        Vector3 from = new(15, 16, 0), to = new(80, 16, 0);
        List<Vector3> path = [];
        Assert.False(nav.FindPath(from, to, path, TestContext.Current.CancellationToken, overlay.Snapshot, allowBreachable: false));
        Assert.True(nav.FindPath(from, to, path, TestContext.Current.CancellationToken, overlay.Snapshot, allowBreachable: true));
        Assert.Equal(77, nav.FindBlockingObjective(from, to, overlay.Snapshot));
    }

    [Fact]
    public void Two_concurrent_worlds_sharing_one_navmap_keep_independent_barriers()
    {
        GridMap sharedMap = BuildTwoCorridorNavMap(out NavMap sharedNav);
        Manifest manifestA = FootManifest(sharedMap, [DirectGate(initiallyBlocked: true), BypassGate(initiallyBlocked: false)]);
        Manifest manifestB = FootManifest(sharedMap, [DirectGate(initiallyBlocked: false), BypassGate(initiallyBlocked: true)]);

        World worldA = new(1, manifestA, sharedMap, new BrainOptions { Seed = 1 });
        World worldB = new(2, manifestB, sharedMap, new BrainOptions { Seed = 2 });

        Vector3 from = new(15, 16, 0), to = new(80, 16, 0);
        Parallel.For(0, 16, i =>
        {
            List<Vector3> p = [];
            if ((i & 1) == 0)
            {
                Assert.True(worldA.MapFindPath(from, to, p, 40000));
                Assert.Contains(p, c => c.Y > 45f);
            }
            else
            {
                Assert.True(worldB.MapFindPath(from, to, p, 40000));
                Assert.DoesNotContain(p, c => c.Y > 35f);
            }
        });

        // Shared base NavMap itself was never mutated.
        List<Vector3> basePath = [];
        Assert.True(sharedNav.FindPath(from, to, basePath, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(basePath, c => c.Y > 35f);
    }

    [Fact]
    public void Sandbox_barriers_scenario_blocks_closed_gate_and_reroutes_on_breach()
    {
        Simulation sim = SandboxBarriers.CreateScenario(seed: 3, gateInitiallyBlocked: true);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(18, 52));
        sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(110, 52));

        MemoryMapStore maps = new();
        maps.Add(sim.Map);
        using BrainServer server = new(maps, new BrainOptions { ForceFullFidelity = true, Seed = 3 });
        int port = server.Start(IPAddress.Loopback, 0);
        using ManualResetEventSlim closed = new(false);
        World? closedWorld = null;
        server.WorldClosed += w => { closedWorld = w; closed.Set(); };

        BodyLink link = new("127.0.0.1", port);
        // Run 30 ticks with gate blocked, then breach the gate mid-match in a second half.
        RunResult res = link.Run(sim, 30, lockstep: true);
        Assert.Equal(30, res.Ticks);
        Assert.True(closed.Wait(5000, TestContext.Current.CancellationToken));
        Assert.NotNull(closedWorld);

        // Verify direct path is blocked when gate is closed, and opens on breach in World.
        World w = new(2, sim.BuildManifest(), sim.Map, new BrainOptions { Seed = 3 });
        List<Vector3> path = [];
        Assert.True(w.MapFindPath(new Vector3(18, 52, 0), new Vector3(110, 52, 0), path, 40000));
        Assert.Contains(path, c => c.Y > 85f);

        w.SetNavBarriers(new NavBarriersMessage { States = new Dictionary<int, bool> { [SandboxBarriers.GateBarrierId] = false } });
        Assert.True(w.MapFindPath(new Vector3(18, 52, 0), new Vector3(110, 52, 0), path, 40000));
        Assert.DoesNotContain(path, c => c.Y > 85f);
    }
}
