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
        Controls =
        [
            new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact"] },
        ],
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        GoalKinds = [GoalKinds.CaptureZone, GoalKinds.InteractTarget],
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() }, Barriers = barriers },
    };

    [Fact]
    public void Protocol_roundtrips_manifest_barriers_and_nav_barriers_message()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        Manifest manifest = FootManifest(map, [DirectGate(initiallyBlocked: true)]);
        Manifest decodedManifest = Json.Decode<Manifest>(Json.Encode(manifest));
        Assert.NotNull(decodedManifest.Space.Barriers);
        BarrierSpec b = Assert.Single(decodedManifest.Space.Barriers!);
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
        world.SetGoals(new GoalsMessage
        {
            Goals = [new CaptureZoneGoal { Id = 10, X = 80, Y = 16, Z = 0, Radius = 4, OwnerTeam = 1 }],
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
        Assert.True(world.Nav.MapFindPath(new Vector3(pos, 0), new Vector3(80, 16, 0), bot.Nav.Path, 40000));
        Assert.DoesNotContain(bot.Nav.Path, c => c.Y > 40f);
        bot.Nav.PathIndex = 0;
        bot.Nav.PathGoal = new Vector2(80, 16);

        // Close the gate mid-path!
        world.SetNavBarriers(new NavBarriersMessage { States = new Dictionary<int, bool> { [1] = true } });
        Assert.True(world.Stats.BarrierRepaths >= 1, "active infantry path crossing newly closed gate must be invalidated");
        Assert.Empty(bot.Nav.Path);

        // Replan must take the northern bypass (y > 45) without wedging.
        List<Vector3> replanned = [];
        Assert.True(world.Nav.MapFindPath(new Vector3(pos, 0), new Vector3(80, 16, 0), replanned, 40000));
        Assert.Contains(replanned, c => c.Y > 45f);
        Assert.True(bot.Nav.Flow is not null && bot.Nav.Flow.SteerPoint(new Vector3(pos, 0)).Y > 20f || replanned.Any(c => c.Y > 45f));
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
        world.SetGoals(sim.BuildObjectives());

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
                if (a.Vehicle.DriveJob is { IsCompleted: false } job && observe.Tick >= a.Vehicle.DriveJobTick)
                    SpinWait.SpinUntil(() => job.IsCompleted, TimeSpan.FromSeconds(5));
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);

            if (!closedGate && bot.Vehicle.DrivePhase == DrivePhase.Going && bot.Vehicle.DrivePath.Count > 0)
            {
                // Initial drive goes straight east through the open gate corridor.
                Assert.DoesNotContain(bot.Vehicle.DrivePath, c => c.Y > 40f);
                sim.SetBarrierBlocked(1, true);
                world.SetNavBarriers(new NavBarriersMessage { States = new Dictionary<int, bool> { [1] = true } });
                closedGate = true;
            }
            if (closedGate && bot.Vehicle.DrivePath.Any(c => c.Y > 40f))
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
                Assert.True(worldA.Nav.MapFindPath(from, to, p, 40000));
                Assert.Contains(p, c => c.Y > 45f);
            }
            else
            {
                Assert.True(worldB.Nav.MapFindPath(from, to, p, 40000));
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
        Assert.True(w.Nav.MapFindPath(new Vector3(18, 52, 0), new Vector3(110, 52, 0), path, 40000));
        Assert.Contains(path, c => c.Y > 85f);

        w.SetNavBarriers(new NavBarriersMessage { States = new Dictionary<int, bool> { [SandboxBarriers.GateBarrierId] = false } });
        Assert.True(w.Nav.MapFindPath(new Vector3(18, 52, 0), new Vector3(110, 52, 0), path, 40000));
        Assert.DoesNotContain(path, c => c.Y > 85f);
    }

    [Fact]
    public void World_MapFindPath_allows_breachable_stand_points_when_requested_and_obstacle_updates_block_without_clearing_barriers()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        Manifest manifest = FootManifest(map, [DirectGate(initiallyBlocked: true, objectiveId: 77)]);
        World world = new(1, manifest, map, new BrainOptions { Seed = 3 });

        Vector3 from = new(15, 16, 0);
        Vector3 insideGate = new(45, 16, 0);
        List<Vector3> path = [];

        Assert.False(world.Nav.MapFindPath(from, insideGate, path, 40000, allowBreachable: false));
        Assert.True(world.Nav.MapFindPath(from, insideGate, path, 40000, allowBreachable: true));

        // Wrecked vehicle cylinder blocks bypass corridor (y=60) without needing structural barrier state changes.
        Vector3 acrossMap = new(80, 16, 0);
        Assert.True(world.Nav.MapFindPath(from, acrossMap, path, 40000));
        world.SetNavBarriers(new NavBarriersMessage
        {
            Obstacles = [new DynamicObstacleSpec { Id = 9001, X = 45, Y = 60, Z = 0, RadiusM = 9f, HeightM = 3f }],
        });
        Assert.False(world.Nav.MapFindPath(from, acrossMap, path, 40000));
        world.Close();
    }

    // ---- New walking fields on a worker (2026-12-24, NavigationSystem.Barriers.cs). ----

    /// <summary>Two corridors, a gate in each, an objective in the east hall, a structure before it in the bypass; the east side has ground of its own, without the bypass.</summary>
    private static World TwoGates(GridMap map, bool directShut, bool wait)
    {
        Manifest manifest = FootManifest(map, [DirectGate(directShut), BypassGate(initiallyBlocked: false)]);
        manifest.Space.PlayAreas = [new PlayAreaSpec { Team = 1, Outline = [[1, 1], [94, 1], [94, 79], [66, 79], [66, 40], [24, 40], [24, 79], [1, 79]] }];
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 11, WaitForDriveRoutes = wait });
        world.AddAgent(0, 0);
        world.AddAgent(1, 1);
        world.SetGoals(TwoGatesObjectives(80));
        return world;
    }

    private static GoalsMessage TwoGatesObjectives(float x) => new()
    {
        Goals =
        [
            new InteractTargetGoal { Id = 10, X = x, Y = 16, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 },
            new InteractTargetGoal { Id = 11, X = 80, Y = 60, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 },
            new InteractTargetGoal { Id = 88, Tool = "repair", X = 45, Y = 60, Z = 0, Radius = 3.5f, OwnerTeam = 1, Progress = 1, Value = 0.9f },
        ],
    };

    /// <summary>Plays from one time to another with nobody moving. Returns how many ticks ran while new ways were being worked out.</summary>
    private static int Stand(World world, ref uint tick, double seconds)
    {
        ObserveFrame observe = new() { EntityCount = 2, AgentCount = 2 };
        ActFrame act = new();
        int pending = 0;
        for (int n = (int)(seconds * 30); n > 0; n--, tick++)
        {
            observe.Tick = tick;
            observe.TimeMs = tick * 100 / 3;
            for (int i = 0; i < 2; i++)
            {
                observe.Entities[i] = new EntityRecord { Id = (uint)i + 1, Kind = EntityKind.Player, Team = (byte)i, Flags = EntityFlags.Alive, X = 15 + 65 * i, Y = 40, Z = 0, Health = 100 };
                observe.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)i + 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
            }
            world.Tick(observe, act);
            pending += world.Nav.NewWaysPending ? 1 : 0;
        }
        return pending;
    }

    /// <summary>Every walk of both sides to both objectives, from all over the map, and what comes before each.</summary>
    private static string WaysOf(World world)
    {
        System.Text.StringBuilder s = new();
        for (int team = 0; team < 2; team++)
            for (int site = 0; site < 2; site++)
            {
                FlowField to = world.Nav.SiteFlow(site, team);
                for (float x = 7; x < 95; x += 4)
                    for (float y = 7; y < 75; y += 4)
                        s.Append(to.DistanceFrom(new Vector3(x, y, 0))).Append(' ').Append(to.SteerPoint(new Vector3(x, y, 0))).Append(' ');
                s.Append(" line ").AppendJoin(',', world.Shooter.FirstLineOf(site, team)).AppendLine();
            }
        return s.ToString();
    }

    private static NavBarriersMessage Gates(bool? direct = null, bool? bypass = null)
    {
        Dictionary<int, bool> states = [];
        if (direct is { } d)
            states[1] = d;
        if (bypass is { } b)
            states[2] = b;
        return new NavBarriersMessage { States = states };
    }

    [Fact]
    public void New_ways_come_a_moment_after_a_gate_shuts_and_are_those_of_a_match_that_began_with_it_shut()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        World world = TwoGates(map, directShut: false, wait: true), shut = TwoGates(map, directShut: true, wait: true);
        string open = WaysOf(world), wanted = WaysOf(shut);
        Assert.NotEqual(open, wanted);
        Assert.True(float.IsFinite(shut.Nav.SiteFlow(0, 0).DistanceFrom(new Vector3(15, 16, 0))));    // round by the bypass
        Assert.False(float.IsFinite(shut.Nav.SiteFlow(0, 1).DistanceFrom(new Vector3(15, 16, 0))));   // which is not the other side's to use
        Assert.NotEmpty(shut.Shooter.FirstLineOf(0, 0));
        uint tick = 0;
        Stand(world, ref tick, 2);

        world.SetNavBarriers(Gates(direct: true));
        Assert.Equal(open, WaysOf(world)); // the old ways meanwhile
        List<Vector3> path = [];
        Assert.True(world.Nav.MapFindPath(new Vector3(15, 16, 0), new Vector3(80, 16, 0), path, 40000)); // a route search knows at once
        Assert.Contains(path, c => c.Y > 45f);
        int pending = Stand(world, ref tick, 2);

        Assert.InRange(pending, 25, 32); // about a second, the same every time
        Assert.Equal(wanted, WaysOf(world));
        Assert.Equal(1, world.Stats.WaysRebuilds);
        Assert.Equal(0, world.Stats.Faults);
        world.Close();
        shut.Close();
    }

    [Fact]
    public void A_gate_that_changes_while_new_ways_are_worked_out_is_not_missed()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        World world = TwoGates(map, directShut: true, wait: true);
        string wanted = WaysOf(world);
        uint tick = 0;
        world.SetNavBarriers(Gates(direct: false));
        Stand(world, ref tick, 0.5);
        world.SetNavBarriers(Gates(direct: true, bypass: true));
        world.SetNavBarriers(Gates(bypass: false));
        Stand(world, ref tick, 3);
        Assert.False(world.Nav.NewWaysPending);
        Assert.Equal(2, world.Stats.WaysRebuilds); // the second has both later changes in it
        Assert.Equal(wanted, WaysOf(world));
        world.Close();
    }

    [Fact]
    public void New_ways_for_the_last_objectives_are_not_taken_for_the_next()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        World world = TwoGates(map, directShut: false, wait: true), other = TwoGates(map, directShut: true, wait: true);
        uint tick = 0;
        world.SetNavBarriers(Gates(direct: true));
        Stand(world, ref tick, 0.2);
        world.SetGoals(TwoGatesObjectives(70));
        other.SetGoals(TwoGatesObjectives(70));
        string wanted = WaysOf(other);
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(wanted, WaysOf(world)); // not for a moment
            Stand(world, ref tick, 0.1);
        }
        Assert.False(world.Nav.NewWaysPending);
        Assert.Equal(0, world.Stats.Faults);
        world.Close();
        other.Close();
    }

    /// <summary>Live, the match never waits for the worker, however late it is; and a match may end in the middle of it.</summary>
    [Fact]
    public void A_live_match_goes_on_until_the_new_ways_are_ready()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        World world = TwoGates(map, directShut: false, wait: false), shut = TwoGates(map, directShut: true, wait: false);
        using ManualResetEventSlim hold = new(false);
        world.Nav.BeforeNewWays = () => hold.Wait(TimeSpan.FromSeconds(20));
        string open = WaysOf(world);
        uint tick = 0;
        world.SetNavBarriers(Gates(direct: true));
        Assert.Equal(150, Stand(world, ref tick, 5)); // the worker is stuck: five seconds of match go by
        Assert.Equal(open, WaysOf(world));
        hold.Set();
        for (int i = 0; i < 1000 && world.Nav.NewWaysPending; i++)
        {
            Thread.Sleep(5);
            Stand(world, ref tick, 0.04);
        }
        Assert.Equal(WaysOf(shut), WaysOf(world));
        world.SetNavBarriers(Gates(direct: false));
        world.Close();
        shut.Close();
    }

    private static TriangleMesh FlatCorridorMesh(float minX, float maxX, float minY, float maxY, float z = 0f) => new(
        [new(minX, minY, z), new(maxX, minY, z), new(maxX, maxY, z), new(minX, maxY, z)],
        [0, 1, 2, 0, 2, 3]);

    private static TriangleMesh BoxTriangleMesh(Vector3 center, Vector3 half)
    {
        float x0 = center.X - half.X, x1 = center.X + half.X;
        float y0 = center.Y - half.Y, y1 = center.Y + half.Y;
        float z0 = center.Z - half.Z, z1 = center.Z + half.Z;
        return new TriangleMesh(
            [
                new(x0, y0, z0), new(x1, y0, z0), new(x1, y1, z0), new(x0, y1, z0),
                new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1),
            ],
            [
                0, 1, 2, 0, 2, 3,
                4, 5, 6, 4, 6, 7,
                0, 1, 5, 0, 5, 4,
                2, 3, 7, 2, 7, 6,
                1, 2, 6, 1, 6, 5,
                3, 0, 4, 3, 4, 7,
            ],
            bucketSize: 2f);
    }

    [Fact]
    public void GridMap_Serialize_Deserialize_preserves_BarrierGeometryMap_v6_and_legacy_when_null()
    {
        TriangleMesh floor = FlatCorridorMesh(0, 80, 0, 40);
        GridMap baseMap = MeshMapBuilder.Build("v6-test", floor, [new MapSeed(new(40, 20, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);

        byte[] rawNull = baseMap.Serialize();
        Assert.Equal(2, BitConverter.ToInt32(rawNull, 4));
        GridMap roundNull = GridMap.Deserialize(rawNull);
        Assert.Null(roundNull.Barriers);

        TriangleMesh gateMesh = BoxTriangleMesh(new Vector3(40, 20, 1.5f), new Vector3(0.15f, 3f, 1.5f));
        BarrierGeometryMap bgm = new([
            new BarrierMesh(1, new Vector3(40, 20, 1.5f), new Vector3(0.15f, 3f, 1.5f), yaw: 0.25f, blocksSight: true, gateMesh),
            new BarrierMesh(2, new Vector3(60, 20, 0.5f), new Vector3(5f, 3f, 0.5f), yaw: 0f, blocksSight: false, mesh: null),
        ]);
        GridMap mapV6 = baseMap.WithBarriers(bgm);
        byte[] rawV6 = mapV6.Serialize();
        Assert.Equal(6, BitConverter.ToInt32(rawV6, 4));
        Assert.True(rawV6.Length > rawNull.Length);

        GridMap roundV6 = GridMap.Deserialize(rawV6);
        Assert.NotNull(roundV6.Barriers);
        BarrierMesh? b1 = roundV6.Barriers!.Find(1);
        BarrierMesh? b2 = roundV6.Barriers!.Find(2);
        Assert.NotNull(b1);
        Assert.NotNull(b2);
        Assert.Equal(new Vector3(40, 20, 1.5f), b1!.Center);
        Assert.Equal(new Vector3(0.15f, 3f, 1.5f), b1.HalfExtents);
        Assert.Equal(0.25f, b1.Yaw, 4);
        Assert.True(b1.BlocksSight);
        Assert.NotNull(b1.Mesh);
        Assert.Equal(12, b1.Mesh!.TriangleCount);
        Assert.False(b1.LineOfSight(new Vector3(38, 20, 1.5f), new Vector3(42, 20, 1.5f)));

        Assert.False(b2!.BlocksSight);
        Assert.Null(b2.Mesh);
    }

    [Fact]
    public void GridMap_LineOfSight_and_Raycast_respect_BarrierMesh_OBB_fallback_and_BlocksSight_false()
    {
        TriangleMesh floor = FlatCorridorMesh(0, 80, 0, 40, z: 10f);
        GridMap baseMap = MeshMapBuilder.Build("los-test", floor, [new MapSeed(new(10, 20, 10.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
        BarrierGeometryMap bgm = new([
            new BarrierMesh(1, new Vector3(20, 20, 11.5f), new Vector3(0.2f, 2f, 1.5f), 0f, blocksSight: true,
                BoxTriangleMesh(new Vector3(20, 20, 11.5f), new Vector3(0.2f, 2f, 1.5f))),
            new BarrierMesh(2, new Vector3(40, 20, 11.5f), new Vector3(0.5f, 2f, 1.5f), 0f, blocksSight: true, mesh: null),
            new BarrierMesh(3, new Vector3(60, 20, 11.5f), new Vector3(4f, 2f, 1f), 0f, blocksSight: false, mesh: null),
        ]);
        GridMap map = baseMap.WithBarriers(bgm);

        NavOverlay overlay = new(map);
        overlay.RegisterBarriers([
            new BarrierDefinition(1, new Vector3(20, 20, 11.5f), new Vector3(0.2f, 2f, 1.5f), 0f, InitiallyBlocked: true, ObjectiveId: null, BlocksSight: true),
            new BarrierDefinition(2, new Vector3(40, 20, 11.5f), new Vector3(0.5f, 2f, 1.5f), 0f, InitiallyBlocked: true, ObjectiveId: null, BlocksSight: true),
            new BarrierDefinition(3, new Vector3(60, 20, 11.5f), new Vector3(4f, 2f, 1f), 0f, InitiallyBlocked: true, ObjectiveId: null, BlocksSight: false),
        ]);
        NavOverlaySnapshot blocked = overlay.Snapshot;

        Assert.False(map.LineOfSight(new Vector3(15, 20, 11.5f), new Vector3(25, 20, 11.5f), blocked));
        Assert.InRange(map.Raycast(new Vector3(15, 20, 11.5f), Vector3.UnitX, 15f, blocked), 4.7f, 4.9f);

        Assert.False(map.LineOfSight(new Vector3(35, 20, 11.5f), new Vector3(45, 20, 11.5f), blocked));
        Assert.InRange(map.Raycast(new Vector3(35, 20, 11.5f), Vector3.UnitX, 15f, blocked), 4.4f, 4.6f);

        Assert.True(map.LineOfSight(new Vector3(52, 20, 11.5f), new Vector3(68, 20, 11.5f), blocked));

        overlay.ApplyUpdate(new Dictionary<int, bool> { [1] = false, [2] = false }, null);
        NavOverlaySnapshot open = overlay.Snapshot;
        Assert.True(map.LineOfSight(new Vector3(15, 20, 11.5f), new Vector3(25, 20, 11.5f), open));
        Assert.Equal(15f, map.Raycast(new Vector3(15, 20, 11.5f), Vector3.UnitX, 15f, open), 3);
        Assert.True(map.LineOfSight(new Vector3(35, 20, 11.5f), new Vector3(45, 20, 11.5f), open));
        Assert.Equal(15f, map.Raycast(new Vector3(35, 20, 11.5f), Vector3.UnitX, 15f, open), 3);
    }

    [Fact]
    public void NavMap_Move_FootBodyMotor_WalkOnMesh_and_GroundVehicle_Step_block_when_closed_and_pass_when_open()
    {
        TriangleMesh floor = FlatCorridorMesh(0, 100, 0, 40, z: 0f);
        GridMap map = MeshMapBuilder.Build("body-move-test", floor, [new MapSeed(new(20, 20, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 1f }, out _)
            .WithNav(NavMeshBuild.Build(floor, NavMeshBuild.Default, out _));
        NavMap nav = map.Nav!;

        NavOverlay overlay = new(map);
        overlay.RegisterBarriers([
            new BarrierDefinition(1, new Vector3(50, 20, 1f), new Vector3(1f, 20f, 2f), 0f, InitiallyBlocked: true, ObjectiveId: 77, BlocksSight: true),
        ]);
        NavOverlaySnapshot closed = overlay.Snapshot;

        long poly = 0;
        Vector3 movedClosed = nav.Move(new Vector3(48.5f, 20f, 0f), new Vector3(53f, 20f, 0f), ref poly, closed);
        Assert.True(movedClosed.X < 49.1f, $"expected NavMap.Move to stop at barrier, got X={movedClosed.X}");

        BotBrain.BodyKit.FootBodyMotor motor = new(new BotBrain.BodyKit.FootMotorConfig());
        Vector2 footPos = new(47.5f, 20f), footVel = Vector2.Zero;
        float footH = 0f, footFall = 0f;
        long footPoly = 0;
        for (int i = 0; i < 30; i++)
            motor.WalkOnMesh(nav, ref footPos, ref footVel, ref footH, ref footFall, ref footPoly, new Vector2(60f, 20f), 0.1f, overlay: closed);
        Assert.True(footPos.X < 49.1f, $"expected WalkOnMesh to stop at barrier, got X={footPos.X}");

        GroundVehicle.Handling apcSpec = new(TopSpeed: 12f, ReverseSpeed: 4f, Accel: 6f, Brake: 8f, TurnRadius: 5f, MaxYawRate: 1f, HalfLength: 2f, HalfWidth: 1.2f);
        GroundVehicle apc = new(apcSpec, new Vector3(44f, 20f, 0f), 0f);
        for (int i = 0; i < 40; i++)
            apc.Step(map, steer: 0f, pedal: 1f, dt: 0.05f, overlay: closed);
        Assert.True(apc.Position.X < 49.1f, $"expected GroundVehicle.Step to stop before barrier, got X={apc.Position.X}");

        overlay.ApplyUpdate(new Dictionary<int, bool> { [1] = false }, null);
        NavOverlaySnapshot open = overlay.Snapshot;

        Vector3 movedOpen = nav.Move(new Vector3(48.5f, 20f, 0f), new Vector3(53f, 20f, 0f), ref poly, open);
        Assert.True(movedOpen.X > 52.5f, $"expected NavMap.Move to cross open barrier, got X={movedOpen.X}");

        for (int i = 0; i < 30; i++)
            motor.WalkOnMesh(nav, ref footPos, ref footVel, ref footH, ref footFall, ref footPoly, new Vector2(60f, 20f), 0.1f, overlay: open);
        Assert.True(footPos.X > 51.5f, $"expected WalkOnMesh to cross open barrier, got X={footPos.X}");

        for (int i = 0; i < 40; i++)
            apc.Step(map, steer: 0f, pedal: 1f, dt: 0.05f, overlay: open);
        Assert.True(apc.Position.X > 51.5f, $"expected GroundVehicle.Step to cross open barrier, got X={apc.Position.X}");
    }

    /// <summary>
    /// A bridge that is down is in the way to its own middle: a bot with a repair kit at its end starts there, where the
    /// tool touches it (2026-12-21), and one further off does not.
    /// </summary>
    [Theory]
    [InlineData(62.8f, true)]
    [InlineData(55f, false)]
    public void A_downed_bridge_is_repaired_from_its_end(float x, bool repairs)
    {
        TriangleMesh floor = FlatCorridorMesh(0, 100, 0, 20, z: 0f);
        GridMap map = MeshMapBuilder.Build("bridge-end-test", floor, [new MapSeed(new(10, 10, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 1f }, out _)
            .WithNav(NavMeshBuild.Build(floor, NavMeshBuild.Default, out _));
        Manifest manifest = FootManifest(map, [new BarrierSpec { Id = 1, X = 70, Y = 10, Z = 0, HalfX = 6f, HalfY = 12f, HalfZ = 2f, InitiallyBlocked = true, ObjectiveId = 77, BlocksSight = false }]);
        manifest.KitCatalog.Add(new ItemSheet { Id = 14, Class = "repair_tool", Use = "structure", Effects = ["repair"], CooldownS = 0.5f, ReachM = 2f }.ToKit());
        World world = new(2, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 42 });
        try
        {
            world.AddAgent(0, 0);
            world.OnChoice(new ChoiceMessage { Slot = 0, Kind = "loadout", Options = [new ChoiceOption { Items = [1, 14] }], Current = 0 });
            world.SetGoals(new GoalsMessage
            {
                Goals =
                [
                    new CaptureZoneGoal { Id = 10, X = 90, Y = 10, Z = 0, Radius = 4, OwnerTeam = 1 },
                    new InteractTargetGoal { Id = 77, Tool = "repair", X = 70, Y = 10, Z = 0, Radius = 2.5f, OwnerTeam = 0, Progress = 0.2f },
                ],
            });
            ObserveFrame obs = new() { EntityCount = 1, AgentCount = 1 };
            ActFrame act = new();
            for (int t = 0; t < 60; t++)
            {
                obs.Tick = (uint)t;
                obs.TimeMs = (uint)(t * 33);
                obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = x, Y = 10, Z = 0, Health = 100 };
                obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
                world.Tick(obs, act);
            }
            Assert.Equal(Goal.Repair, world.Agents[0].Goal);
            Assert.Equal(repairs, world.Stats.RepairTicks > 0);
        }
        finally
        {
            world.Close();
        }
    }

    /// <summary>
    /// The way to a structure to work on goes round a barrier that is shut, or there is none; only the structure's own barrier may
    /// be run into, and only for work done by touching it (live 2026-12-28: half of all stucks, against gates of their own).
    /// </summary>
    [Theory]
    [InlineData(80, 16, 88, false, true)]  // something in the far hall, the other corridor open: round by it
    [InlineData(80, 16, 88, true, false)]  // and shut as well: no way
    [InlineData(45, 16, 77, true, true)]   // the shut gate itself
    [InlineData(45, 16, -1, true, false)]  // but not when touching it is no use
    [InlineData(41, 16, -1, true, true)]   // a place in front of the gate, on floor the gate has marked
    public void The_way_to_work_goes_through_no_shut_barrier_but_its_own(float x, float y, int own, bool bypassShut, bool found)
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        World world = new(1, FootManifest(map, [DirectGate(initiallyBlocked: true), BypassGate(bypassShut, objectiveId: 89)]), map, new BrainOptions { Seed = 3 });
        List<Vector3> path = [];
        Assert.Equal(found, world.Nav.MapFindPathToWork(new Vector3(15, 16, 0), new Vector3(x, y, 0), path, 40000, own, 0));
        if (x > 65 && found)
            Assert.Contains(path, p => p.Y > 50);
        world.Close();
    }

    /// <summary>A bot with a repair kit at x, held where it is, and something of its side's broken: at the far end of a hall behind a shut gate, or the shut thing itself.</summary>
    private static World Mender(bool behindGate, bool bypassShut, Vector2 at, int ticks, bool setOff = false)
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        Manifest manifest = FootManifest(map, [DirectGate(initiallyBlocked: true), BypassGate(bypassShut, objectiveId: 89)]);
        manifest.KitCatalog.Add(new ItemSheet { Id = 14, Class = "repair_tool", Use = "structure", Effects = ["repair"], CooldownS = 0.5f, ReachM = 2f }.ToKit());
        World world = new(2, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 42 });
        world.AddAgent(0, 0);
        world.OnChoice(new ChoiceMessage { Slot = 0, Kind = "loadout", Options = [new ChoiceOption { Items = [1, 14] }], Current = 0 });
        world.SetGoals(new GoalsMessage
        {
            Goals =
            [
                new CaptureZoneGoal { Id = 10, X = 15, Y = 60, Z = 0, Radius = 4, OwnerTeam = 1 },
                behindGate ? new InteractTargetGoal { Id = 90, Tool = "repair", X = 75, Y = 16, Z = 0, Radius = 2.5f, OwnerTeam = 0, Progress = 0.2f, Value = 1f }
                    : new InteractTargetGoal { Id = 77, Tool = "repair", X = 45, Y = 16, Z = 0, Radius = 2.5f, OwnerTeam = 0, Progress = 0.2f, Value = 1f },
            ],
        });
        ObserveFrame obs = new() { EntityCount = 1, AgentCount = 1 };
        ActFrame act = new();
        for (int t = 0; t < ticks; t++)
        {
            obs.Tick = (uint)t;
            obs.TimeMs = (uint)(t * 33);
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Z = 0, Health = 100 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
            if (setOff && t == 5)
            {
                world.Ctx.SetGoal(world.Agents[0], Goal.Repair);
                (world.Agents[0].Objectives.RepairSite, world.Agents[0].Nav.HasSteer) = (0, false);
            }
            world.Tick(obs, act);
        }
        world.Close();
        Assert.Equal(0, world.Stats.Faults);
        return world;
    }

    [Fact]
    public void Nobody_sets_off_to_mend_what_is_behind_a_shut_gate()
    {
        World shut = Mender(behindGate: true, bypassShut: true, new Vector2(38, 16), 12, setOff: true);
        Assert.True(shut.Stats.RepairNoRoutes > 0, $"goal {shut.Agents[0].Goal}");
        Assert.NotEqual(Goal.Repair, shut.Agents[0].Goal);
        World open = Mender(behindGate: true, bypassShut: false, new Vector2(38, 16), 12, setOff: true);
        Assert.Equal(0, open.Stats.RepairNoRoutes);
        Assert.Equal(Goal.Repair, open.Agents[0].Goal);
        Assert.True(open.Agents[0].Nav.Steer.X < 38, $"steers for {open.Agents[0].Nav.Steer}"); // back out of the corridor, not at the gate
    }

    /// <summary>One that gets nowhere on its way to mend something leaves it after three times stuck, for a while.</summary>
    [Fact]
    public void A_mender_that_is_stuck_gives_the_trip_up()
    {
        World world = Mender(behindGate: false, bypassShut: true, new Vector2(30, 16), 30 * 9);
        Assert.True(world.Stats.WorkTripsGivenUp >= 1, $"goal {world.Agents[0].Goal}, stuck {world.Stats.StuckEvents}");
        Assert.True(world.Stats.RepairNoRoutes >= 1);
        Assert.True(world.Stats.WorkTripsGivenUp <= 2, "went straight back to it");
        Assert.Equal(0, world.Stats.RepairTicks);
    }

    /// <summary>The hops out of the spawn wait for the feet: none while it still stands there taking its beat.</summary>
    [Fact]
    public void Nobody_hops_on_the_spot_before_setting_off()
    {
        GridMap map = BuildTwoCorridorNavMap(out _);
        Manifest manifest = FootManifest(map);
        manifest.Controls[0].Actions.Add("jump");
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        world.AddAgent(0, 0);
        Agent a = world.Agents[0];
        ObserveFrame obs = new() { EntityCount = 1, AgentCount = 1 };
        ActFrame act = new();
        float x = 15;
        for (int t = 0; t < 150; t++)
        {
            obs.Tick = (uint)t;
            obs.TimeMs = (uint)(t * 33);
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = x, Y = 30, Z = 0, Health = 100 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
            if (t == 5)
                (a.Combat.SpawnHopsLeft, a.Combat.SpawnHopNextAt, a.Spawn.BeatUntil) = (2, 0, 2.5);
            world.Tick(obs, act);
            if (t is > 5 and < 74)
                Assert.True(a.Combat.SpawnHopsLeft == 2 && !a.Intent.Jump, $"hopped at tick {t}");
            else if (t >= 80)
                x += 0.05f; // it walks
        }
        Assert.True(a.Combat.SpawnHopsLeft < 2, "never hopped once it was on its way");
        world.Close();
    }

    /// <summary>
    /// A barrier marks whole the floor polygons it touches, and those reach far past it: a body walks up to the
    /// barrier's own box, not to the edge of the marked floor (bots stopped 11 m short of gates, live 2026-12-21).
    /// </summary>
    [Fact]
    public void A_body_walks_right_up_to_a_closed_gate_on_a_large_floor_polygon()
    {
        TriangleMesh floor = FlatCorridorMesh(0, 100, 0, 40, z: 0f);
        GridMap map = MeshMapBuilder.Build("gate-reach-test", floor, [new MapSeed(new(20, 20, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 1f }, out _)
            .WithNav(NavMeshBuild.Build(floor, NavMeshBuild.Default, out _));
        NavOverlay overlay = new(map);
        overlay.RegisterBarriers([new BarrierDefinition(1, new Vector3(50, 20, 1f), new Vector3(1f, 4f, 2f), 0f, InitiallyBlocked: true, ObjectiveId: 77, BlocksSight: true)]);
        BotBrain.BodyKit.FootBodyMotor motor = new(new BotBrain.BodyKit.FootMotorConfig());
        foreach (float from in new[] { 20f, 80f })
        {
            Vector2 at = new(from, 20f), speed = Vector2.Zero;
            float height = 0f, fall = 0f;
            long polygon = 0;
            for (int i = 0; i < 400; i++)
                motor.WalkOnMesh(map.Nav!, ref at, ref speed, ref height, ref fall, ref polygon, at + new Vector2(from < 50 ? 0.2f : -0.2f, 0), 0.033f, overlay: overlay.Snapshot);
            float gap = MathF.Abs(at.X - 50f) - 1f;
            Assert.InRange(gap, 0f, 1f);
        }
    }

    /// <summary>A charge is set on a gate from its outside when its middle is out of reach; from further off it is not begun, and a bot that gets no nearer gives it up.</summary>
    [Theory]
    [InlineData(63.8f, true)]
    [InlineData(50f, false)]
    public void A_gate_is_charged_by_touch_and_left_when_it_cannot_be_reached(float x, bool charges)
    {
        TriangleMesh floor = FlatCorridorMesh(0, 100, 0, 20, z: 0f);
        GridMap map = MeshMapBuilder.Build("gate-touch-test", floor, [new MapSeed(new(10, 10, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 1f }, out _)
            .WithNav(NavMeshBuild.Build(floor, NavMeshBuild.Default, out _));
        Manifest manifest = FootManifest(map, [new BarrierSpec { Id = 1, X = 70, Y = 10, Z = 1, HalfX = 5f, HalfY = 12f, HalfZ = 2f, InitiallyBlocked = true, ObjectiveId = 77, BlocksSight = true }]);
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 11 });
        try
        {
            world.AddAgent(0, 0);
            world.SetGoals(new GoalsMessage
            {
                Goals =
                [
                    new CaptureZoneGoal { Id = 10, X = 90, Y = 10, Z = 0, Radius = 4, OwnerTeam = 1 },
                    new InteractTargetGoal { Id = 77, Tool = "repair", X = 70, Y = 10, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = 1f },
                ],
            });
            ObserveFrame obs = new() { EntityCount = 1, AgentCount = 1 };
            ActFrame act = new();
            for (int t = 0; t < 30 * 30; t++)
            {
                obs.Tick = (uint)t;
                obs.TimeMs = (uint)(t * 33);
                obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = x, Y = 10, Z = 0, Health = 100 };
                obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
                world.Tick(obs, act);
            }
            Assert.True(world.Stats.ChargesStarted >= 1);
            Assert.Equal(charges, world.Stats.ChargeTicks > 0);
            Assert.Equal(charges, world.Stats.ChargesUnreached == 0);
            Assert.Equal(0, world.Stats.Faults);
        }
        finally
        {
            world.Close();
        }
    }

    [Fact]
    public void World_TryTaskBlockingBarrier_assigns_charge_for_hostile_barrier_and_repair_for_downed_friendly_barrier()
    {
        TriangleMesh floor = FlatCorridorMesh(0, 100, 0, 20, z: 0f);
        GridMap map = MeshMapBuilder.Build("proactive-barrier-test", floor, [new MapSeed(new(10, 10, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 1f }, out _)
            .WithNav(NavMeshBuild.Build(floor, NavMeshBuild.Default, out _));

        BarrierSpec corridorBarrier = new()
        {
            Id = 1, X = 70, Y = 10, Z = 1, HalfX = 1.5f, HalfY = 12f, HalfZ = 2f,
            InitiallyBlocked = true, ObjectiveId = 77, BlocksSight = true,
        };

        // Case 1: hostile standing barrier blocks path to hold_zone -> bot switches to Goal.Charge on it.
        Manifest chargeManifest = FootManifest(map, [corridorBarrier]);
        World chargeWorld = new(1, chargeManifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 11 });
        try
        {
            chargeWorld.AddAgent(0, 0);
            chargeWorld.SetGoals(new GoalsMessage
            {
                Goals =
                [
                    new CaptureZoneGoal { Id = 10, X = 90, Y = 10, Z = 0, Radius = 4, OwnerTeam = 1 },
                    new InteractTargetGoal { Id = 77, Tool = "repair", X = 67, Y = 10, Z = 0, Radius = 3.5f, OwnerTeam = 1, Progress = 1f },
                ],
            });
            ObserveFrame obs = new() { EntityCount = 1, AgentCount = 1 };
            ActFrame act = new();
            for (int t = 0; t < 15; t++)
            {
                obs.Tick = (uint)t;
                obs.TimeMs = (uint)(t * 33);
                obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 8, Y = 10, Z = 0, Health = 100 };
                obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
                chargeWorld.Tick(obs, act);
            }
            Agent charger = chargeWorld.Agents[0];
            Assert.Equal(Goal.Charge, charger.Goal);
            Assert.Equal(0, charger.Objectives.ChargeSite);
            Assert.False(charger.Objectives.ChargeDefuse);
        }
        finally
        {
            chargeWorld.Close();
        }

        // Case 2: friendly destroyed barrier (e.g., blown bridge) blocks path + bot has repair kit -> Goal.Repair.
        Manifest repairManifest = FootManifest(map, [corridorBarrier]);
        repairManifest.KitCatalog.Add(new ItemSheet
        {
            Id = 14, Class = "repair_tool", Use = "structure", Effects = ["repair"], CooldownS = 0.5f, ReachM = 2f,
        }.ToKit());
        World repairWorld = new(2, repairManifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 42 });
        try
        {
            repairWorld.AddAgent(0, 0);
            repairWorld.OnChoice(new ChoiceMessage { Slot = 0, Kind = "loadout", Options = [new ChoiceOption { Items = [1, 14] }], Current = 0 });
            repairWorld.SetGoals(new GoalsMessage
            {
                Goals =
                [
                    new CaptureZoneGoal { Id = 10, X = 90, Y = 10, Z = 0, Radius = 4, OwnerTeam = 1 },
                    new InteractTargetGoal { Id = 77, Tool = "repair", X = 67, Y = 10, Z = 0, Radius = 3.5f, OwnerTeam = 0, Progress = 0.2f },
                ],
            });
            ObserveFrame obs = new() { EntityCount = 1, AgentCount = 1 };
            ActFrame act = new();
            for (int t = 0; t < 15; t++)
            {
                obs.Tick = (uint)t;
                obs.TimeMs = (uint)(t * 33);
                obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 8, Y = 10, Z = 0, Health = 100 };
                obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
                repairWorld.Tick(obs, act);
            }
            Agent engineer = repairWorld.Agents[0];
            Assert.False(engineer.Gear!.Forgot);
            Assert.Equal(Goal.Repair, engineer.Goal);
            Assert.Equal(0, engineer.Objectives.RepairSite);
        }
        finally
        {
            repairWorld.Close();
        }
    }
}
