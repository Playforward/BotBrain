using System.Text.Json.Nodes;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Driving (the <c>drive</c> mode; VehicleRacingModule.Driving.cs, GroundVehicle, SandboxVehicles):
/// the kinematic vehicle on its own, and brain and sandbox together, on an
/// open field and on a real level when its package is on this machine.
/// </summary>
public sealed class DriveTests
{
    /// <summary>
    /// A real level to drive on, for those who have one: a JSON file named by <c>BOTBRAIN_DRIVE_LEVEL</c>, or
    /// <c>maps/drive-test.json</c> in this checkout. Its paths are from the file's own folder:
    /// <code>{ "package": "level.bbmap", "objectives": "level.objectives.json", "vehicle": { "class": 0, "team": 0, "x": 1, "y": 2, "z": 3, "yaw_deg": 45, "eye_m": 2.6 }, "driver": [1, 2] }</code>
    /// </summary>
    private static string? LevelFile()
    {
        if (Environment.GetEnvironmentVariable("BOTBRAIN_DRIVE_LEVEL") is { Length: > 0 } named)
            return named;
        for (DirectoryInfo? d = new(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "BotBrain.slnx")))
                return Path.Combine(d.FullName, "maps", "drive-test.json") is { } own && File.Exists(own) ? own : null;
        return null;
    }

    private static readonly GroundVehicle.Handling Apc = new(15, 5, 3, 6, 8, 50 * MathF.PI / 180, 3.15f, 1.5f);

    /// <summary>An APC-like vehicle: driver, one gun, passengers; spawn share for riders.</summary>
    internal static SandboxVehicles Vehicles(Simulation sim, string placed, string runOver = "")
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-drive-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, $$"""
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive", "shielded": true }, { "role": "gunner", "mode": "turret", "gun": 0, "shielded": true },
                           { "role": "passenger", "mode": "ride", "count": 6 } ],
                "guns": [ { "items": [200], "yaw_deg": null, "pitch_deg": [-11, 57], "shots_to_overheat": 12, "cool_s": 2, "overheat_s": 5 } ],
                "drive": { "top_speed_ms": 15, "reverse_speed_ms": 5, "accel_ms2": 3, "brake_ms2": 6, "turn_radius_m": 8, "max_yaw_deg_s": 50, "length_m": 6.3, "width_m": 3 } } ],
              "items": [ { "id": 200, "class": "lmg", "fire": "auto", "mag": 250, "rounds_per_s": 2.5, "range_m": [0, 300] } ],
              "guns_sim": { "200": { "damage": 120, "refire_s": 0.4 } },
              {{runOver}}
              "placed": [ {{placed}} ] }
            """);
        SandboxVehicles vehicles = new(file, sim.Map, sim.Interacts?.Infos().ToList());
        File.Delete(file);
        return vehicles;
    }

    internal static World Run(Simulation sim, int ticks, Action<Simulation, World, int>? eachTick = null, ulong seed = 1)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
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
            eachTick?.Invoke(sim, world, t);
        }
        return world;
    }

    /// <summary>
    /// On a real level: a bot at the wheel of its side's APC on the
    /// spawn line, the three posts nobody's, drives it a long way forward
    /// and parks short of a post, then gets out (or takes the gun).
    /// </summary>
    [Fact]
    public void A_bot_drives_its_sides_APC_from_the_spawn_line_to_short_of_a_post()
    {
        string? file = LevelFile();
        Assert.SkipWhen(file is null, "no real level to drive on here (see LevelFile)");
        JsonNode level = JsonNode.Parse(File.ReadAllText(file!))!;
        string At(string name) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file!))!, (string)level[name]!);
        string packagePath = At("package"), objectivesPath = At("objectives");
        Assert.SkipWhen(!File.Exists(packagePath) || !File.Exists(objectivesPath), "the real level files named in drive-test.json are not accessible here");
        GridMap map = GridMap.Deserialize(File.ReadAllBytes(packagePath));
        Simulation sim = new(map, 3) { Interacts = new InteractObjectives(objectivesPath) };
        sim.Vehicles = Vehicles(sim, level["vehicle"]!.ToJsonString());
        SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
        SimPlayer driver = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2((float)level["driver"]![0]!, (float)level["driver"]![1]!));
        SandboxVehicles.Put(driver, apc, 0);
        Vector3 home = apc.Position;
        string log = "";
        Run(sim, 30 * 120, (s, w, t) =>
        {
            if (t % 60 == 0)
                log += $"\nt {t / 30} ({apc.Position.X:F0},{apc.Position.Y:F0}) v {apc.Motion!.Speed:F1} {apc.Motion.BlockedBy} driver {(driver.Vehicle is null ? "out" : "in")}";
        });
        float travelled = Vector2.Distance(new Vector2(apc.Position.X, apc.Position.Y), new Vector2(home.X, home.Y));
        float toPost = sim.Interacts.Infos().Min(o => Vector2.Distance(new Vector2(o.X, o.Y), new Vector2(apc.Position.X, apc.Position.Y)));
        Assert.True(travelled > 100, $"the APC went {travelled:F0} m from home{log}");
        Assert.InRange(toPost, 20, 110);
        Assert.True(driver.Vehicle is null || driver.Seat != apc.DriverSeat, "the driver got out or took the gun once parked");
    }

    /// <summary>An open field with one post nobody holds at its east end.</summary>
    internal static Simulation FieldWithPost(out PlaceGoal post)
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 7);
        string file = Path.Combine(Path.GetTempPath(), $"bb-drive-post-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "objectives": [ { "id": 0, "name": "Post", "x": 236, "y": 128, "z": 0, "radius": 2.5, "owner": 255, "requires": [],
                                "work": 3, "hold": 20, "undo": 3, "retake": true } ] }
            """);
        sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        post = sim.Interacts.Infos().Single();
        return sim;
    }

    /// <summary>The model on its own: full lock at a steady speed goes round a circle of the turning radius, never faster than its top yaw rate.</summary>
    [Fact]
    public void A_vehicle_on_full_lock_turns_on_its_turning_circle()
    {
        GridMap map = MapGenerator.Generate(5, 256, buildings: false);
        Vector3 start = new(128, 128, map.GroundAt(new Vector2(128, 128)));
        GroundVehicle v = new(Apc, start, 0);
        for (int t = 0; t < 30 * 6; t++)
            v.Step(map, 0, 0.4f, 1 / 30f); // up to 6 m/s
        float speed = v.Speed;
        Assert.InRange(speed, 5.5f, 6.5f);
        float minX = float.MaxValue, maxX = float.MinValue;
        for (int t = 0; t < 30 * 12; t++)
        {
            v.Step(map, -1, 0.4f, 1 / 30f); // full left
            minX = MathF.Min(minX, v.Position.X);
            maxX = MathF.Max(maxX, v.Position.X);
        }
        Assert.InRange((maxX - minX) / 2, 7f, 9f); // the turning radius, 8 m
    }

    /// <summary>Brakes, then backs up once stopped; with no pedal it rolls to a stop.</summary>
    [Fact]
    public void The_pedal_brakes_then_reverses_and_nothing_held_rolls_to_a_stop()
    {
        GridMap map = MapGenerator.Generate(5, 256, buildings: false);
        GroundVehicle v = new(Apc, new Vector3(60, 128, map.GroundAt(new Vector2(60, 128))), 0);
        for (int t = 0; t < 30 * 8; t++)
            v.Step(map, 0, 1, 1 / 30f);
        Assert.InRange(v.Speed, 14f, 15.01f); // top speed, about 8 s on full throttle
        for (int t = 0; t < 30 * 3; t++)
            v.Step(map, 0, -1, 1 / 30f);
        Assert.True(v.Speed < 0, $"backing up after the stop: {v.Speed}");
        for (int t = 0; t < 30 * 6; t++)
            v.Step(map, 0, 0, 1 / 30f);
        Assert.Equal(0f, v.Speed);
    }

    /// <summary>
    /// Riders in a vehicle of their side, nobody at its wheel, far from the
    /// post their team should take: one climbs into the driver's seat and
    /// drives it, and it stops well short of the post.
    /// </summary>
    [Fact]
    public void A_rider_in_a_vehicle_far_from_the_post_takes_the_wheel_and_drives_it_forward()
    {
        Simulation sim = FieldWithPost(out PlaceGoal post);
        sim.Vehicles = Vehicles(sim, """{ "class": 0, "team": 0, "x": 24, "y": 128, "yaw_deg": 0, "eye_m": 2.6 }""");
        SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
        for (int i = 0; i < 4; i++)
        {
            SimPlayer rider = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(26, 128));
            SandboxVehicles.Put(rider, apc, 7 - i);
        }
        float nearest = float.MaxValue;
        bool driven = false;
        World world = Run(sim, 30 * 60, (s, w, t) =>
        {
            driven |= apc.Seats[0] is not null;
            nearest = MathF.Min(nearest, Vector2.Distance(new Vector2(apc.Position.X, apc.Position.Y), new Vector2(post.X, post.Y)));
        });
        Assert.True(driven, "someone took the wheel");
        Assert.True(sim.Vehicles.WheelTakes >= 1);
        float travelled = apc.Position.X - 24;
        Assert.True(travelled > 100, $"it went {travelled:F0} m");
        Assert.InRange(nearest, 20, 110); // parked short of the post, not on it
        Assert.True(world.Stats.DrivesPlanned >= 1);
    }

    /// <summary>
    /// A driven vehicle hits a body on foot at speed: hurt by the reference game's rule (35 a
    /// m/s over 7), once a second at most, and pushed out of the hull; below
    /// 7 m/s only pushed.
    /// </summary>
    [Fact]
    public void A_vehicle_at_speed_runs_over_whoever_stands_in_its_way()
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 3);
        sim.Vehicles = Vehicles(sim, """{ "class": 0, "team": 0, "x": 20, "y": 128, "yaw_deg": 0, "eye_m": 2.6 }""");
        SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
        SimPlayer driver = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 130));
        SandboxVehicles.Put(driver, apc, 0);
        SimPlayer victim = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(110, 128));
        List<(SimPlayer Victim, float Amount)> hurt = [];
        float speedAtHit = 0;
        for (int t = 0; t < 30 * 15 && hurt.Count == 0; t++)
        {
            driver.MoveX = 0;
            driver.MoveY = 1;
            sim.Vehicles.StepVehicles(sim.Players, t / 30f, 1 / 30f, sim.Map, [], (q, by, amount) => hurt.Add((q, amount)));
            speedAtHit = apc.Motion!.Speed;
        }
        (SimPlayer who, float amount) = Assert.Single(hurt);
        Assert.Same(victim, who);
        Assert.Equal(35f * (speedAtHit - 7f), amount, 1f);
        Vector2 local = victim.Position - new Vector2(apc.Position.X, apc.Position.Y);
        Assert.True(MathF.Abs(local.Y) > 1.5f, $"pushed clear to the side: {local}");
    }

    /// <summary>The handling goes through the manifest's JSON, and the sandbox declares the drive mode.</summary>
    [Fact]
    public void The_drive_mode_and_handling_round_trip_the_manifest()
    {
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 3);
        sim.Vehicles = Vehicles(sim, """{ "class": 0, "team": 0, "x": 20, "y": 30, "yaw_deg": 0, "eye_m": 2.6 }""");
        Manifest manifest = Json.Decode<Manifest>(Json.Encode(sim.BuildManifest()));
        Assert.True(manifest.HasControl("drive"));
        DriveSpec drive = manifest.Vehicles[0].Drive!;
        Assert.Equal(15f, drive.TopSpeedMs);
        Assert.Equal(8f, drive.TurnRadiusM);
        Assert.Equal(3f, drive.WidthM);
    }

    /// <summary>
    /// A post beside the line a vehicle drives: the walkers' mesh only goes
    /// round the post itself, so the vehicle's middle has floor all the way,
    /// but its hull's corner meets the post. It stops there (it does not
    /// clip through), resting on the level's ground, not the mesh's floor.
    /// </summary>
    [Fact]
    public void A_hull_stops_at_a_post_beside_its_line_that_the_mesh_lets_its_middle_pass()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        Quad(new(0, 0, 0), new(80, 0, 0), new(80, 40, 0), new(0, 40, 0));
        // A 0.3 m post 2 m tall, its near face 1.05 m off the line y = 20 (inside a 1.5 m half width).
        Vector3[] foot = [new(40, 21.05f, 0), new(40.3f, 21.05f, 0), new(40.3f, 21.35f, 0), new(40, 21.35f, 0)];
        Vector3 up = new(0, 0, 2);
        for (int k = 0; k < 4; k++)
            Quad(foot[k], foot[(k + 1) % 4], foot[(k + 1) % 4] + up, foot[k] + up);
        TriangleMesh mesh = new([.. v], [.. t]);
        NavMap nav = BotBrain.MapTool.NavMeshBuild.Build(mesh, BotBrain.MapTool.NavMeshBuild.Default, out _);
        nav.KeepReachable([new Vector3(10, 20, 0)]);
        GridMap map = new GridMap("post", 8, 4, 10f, new byte[32], [], mesh: mesh).WithNav(nav);
        Assert.True(nav.StraightWalk(new Vector3(10, 20, 0), new Vector3(70, 20, 0)), "the mesh lets the middle pass");

        Vector3 start = new(10, 20, 0);
        Assert.True(nav.Snap(start, 1f, out Vector3 floor));
        GroundVehicle vehicle = new(Apc, floor, 0);
        for (int tick = 0; tick < 30 * 12; tick++)
            vehicle.Step(map, 0, 0.5f, 1 / 30f);
        Assert.InRange(vehicle.Position.X, 30f, 40f);
        Assert.Equal(0f, vehicle.Speed);
        Assert.InRange(vehicle.GroundZ, -0.05f, 0.05f); // on the ground the triangles give
    }

    /// <summary>
    /// A vehicle stopped by something its hull met is still on the floor it was on. Until 2026-12-21 it was left on the
    /// piece it had been about to enter, and every later move started from the wrong place: it stood frozen, forwards and back.
    /// </summary>
    [Fact]
    public void A_vehicle_stopped_by_its_hull_stays_on_its_own_piece_of_floor()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        Quad(new(0, 0, 0), new(80, 0, 0), new(80, 40, 0), new(0, 40, 0));
        Vector3 up = new(0, 0, 2);
        foreach ((float x, float y) in new[] { (40f, 21.05f), (30f, 12f), (52f, 27f), (46f, 10f), (24f, 30f) })
        {
            Vector3[] foot = [new(x, y, 0), new(x + 0.3f, y, 0), new(x + 0.3f, y + 0.3f, 0), new(x, y + 0.3f, 0)];
            for (int k = 0; k < 4; k++)
                Quad(foot[k], foot[(k + 1) % 4], foot[(k + 1) % 4] + up, foot[k] + up);
        }
        TriangleMesh mesh = new([.. v], [.. t]);
        NavMap nav = BotBrain.MapTool.NavMeshBuild.Build(mesh, BotBrain.MapTool.NavMeshBuild.Default, out _);
        nav.KeepReachable([new Vector3(10, 20, 0)]);
        GridMap map = new GridMap("posts", 8, 4, 10f, new byte[32], [], mesh: mesh).WithNav(nav);
        int stopped = 0;
        for (float y = 6; y <= 34; y += 0.5f)
        {
            for (float yaw = -0.6f; yaw <= 0.6f; yaw += 0.1f)
            {
                Assert.True(nav.Snap(new Vector3(8, y, 0), 1f, out Vector3 floor));
                GroundVehicle vehicle = new(Apc, floor, yaw);
                for (int tick = 0; tick < 30 * 8; tick++)
                {
                    long on = vehicle.Polygon;
                    Vector3 at = vehicle.Position;
                    vehicle.Step(map, 0, 0.6f, 1 / 30f);
                    if (vehicle.BlockedBy != "hull" || on == 0)
                        continue;
                    stopped++;
                    Assert.Equal(at, vehicle.Position);
                    Assert.True(on == vehicle.Polygon, $"stopped at ({at.X:F1}, {at.Y:F1}) but left on another piece of floor");
                    break;
                }
            }
        }
        Assert.True(stopped > 20, $"only {stopped} runs met a post");
    }

    /// <summary>
    /// A route that gets only part of the way moves an ordinary drive's parking spot to its end, but not the goal of a
    /// vehicle to bring in: until 2026-12-21 that moved too, and a transport stood 40 m short of its arrival for good.
    /// </summary>
    [Fact]
    public void A_part_way_route_never_moves_the_goal_of_a_vehicle_to_bring_in()
    {
        Vector3 goal = new(100, 0, 0), end = new(60, 0, 0);
        List<Vector3> path = [new(30, 0, 0), end];
        Assert.Equal(end, VehicleRacingModule.EndAtPark(path, goal, keepGoal: false));
        Assert.Equal(goal, VehicleRacingModule.EndAtPark(path, goal, keepGoal: true));
        Assert.Equal(end, path[^1]);
        path = [new(30, 0, 0), new(99, 1, 0)];
        Assert.Equal(goal, VehicleRacingModule.EndAtPark(path, goal, keepGoal: true));
        Assert.Equal(goal, path[^1]);
    }

    /// <summary>A driver gets out only for a roadblock its route runs into, not one it passes: transports were left at full speed for one 15 m to the side.</summary>
    [Fact]
    public void Only_a_roadblock_on_the_route_is_in_a_drivers_way()
    {
        List<Vector3> path = [new(20, 0, 0), new(20, 40, 0)];
        Assert.True(VehicleRacingModule.OnTheWay(default, 0, path, 0, new Vector2(20, 4), 4));     // round the corner, on the route
        Assert.True(VehicleRacingModule.OnTheWay(default, 0, [], 0, new Vector2(12, 0), 4));       // off the nose, where a route ends short of it
        Assert.False(VehicleRacingModule.OnTheWay(default, 0, path, 0, new Vector2(10, 15), 4));   // beside the road
        Assert.False(VehicleRacingModule.OnTheWay(default, 0, path, 0, new Vector2(-12, 0), 4));   // behind
        Assert.False(VehicleRacingModule.OnTheWay(default, 0, path, 0, new Vector2(20, 30), 4));   // on the route, but still far off
    }
}
