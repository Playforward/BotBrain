using BotBrain.BodyKit;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Numerics;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class FlowTests
{
    private static Manifest TestManifest(GridMap map, List<KitEntrySpec>? items = null) => new()
    {
        Title = "flow-test",
        Build = "0",
        TickHz = 30,
        LookOutput = "stick",
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                Actions = ["fire", "sprint", "reload", "crouch", "prone", "aim", "interact"],
                Move = new MoveSpec { WalkMS = 4.2f, SprintMS = 6.5f, CrouchMS = 2.0f },
            },
            new ControlContract { ModeId = (byte)ControlMode.Turret, Name = "turret", Locomotion = Locomotions.Turret, Actions = ["fire"] },
        ],
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        GoalKinds = [GoalKinds.InteractTarget],
        KitCatalog = items ??
        [
            new ItemSheet { Id = 1, Class = "rifle", RangeM = [0, 60] }.ToKit(),
            new ItemSheet { Id = 2, Class = "sniper", RangeM = [0, 150] }.ToKit(),
        ],
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
    };

    private static GridMap BuildGrid(string id, int sizeM, Action<byte[], int, float>? carveWalls = null, List<MapPoint>? points = null)
    {
        const float cellSize = 2f;
        int w = sizeM / 2;
        byte[] blocked = new byte[w * w];
        for (int x = 0; x < w; x++)
            blocked[x] = blocked[(w - 1) * w + x] = 1;
        for (int y = 0; y < w; y++)
            blocked[y * w] = blocked[y * w + w - 1] = 1;
        carveWalls?.Invoke(blocked, w, cellSize);
        return new GridMap(id, w, w, cellSize, blocked, points ?? []);
    }

    private static void WallRect(byte[] blocked, int w, float cellSize, float x0, float y0, float x1, float y1)
    {
        int cx0 = Math.Clamp((int)MathF.Floor(x0 / cellSize), 0, w - 1);
        int cx1 = Math.Clamp((int)MathF.Floor(x1 / cellSize), 0, w - 1);
        int cy0 = Math.Clamp((int)MathF.Floor(y0 / cellSize), 0, w - 1);
        int cy1 = Math.Clamp((int)MathF.Floor(y1 / cellSize), 0, w - 1);
        for (int y = cy0; y <= cy1; y++)
            for (int x = cx0; x <= cx1; x++)
                blocked[y * w + x] = 1;
    }

    private static void StepWorld(World world, ObserveFrame frame, ActFrame act, int ticks, uint startTick = 0, uint stepMs = 33)
    {
        for (int i = 0; i < ticks; i++)
        {
            frame.Tick = startTick + (uint)i;
            frame.TimeMs = (startTick + (uint)i) * stepMs;
            world.Tick(frame, act);
        }
    }

    [Fact]
    public void Flow_grid_heats_decays_priors_and_isolates_teams()
    {
        GridMap map = BuildGrid("flow-decay", 200);
        World world = new(1, TestManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 1 });

        ObserveFrame frame = new();
        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 1, startTick: 30, stepMs: 1000 / 30);

        Vector2 hot = new(140, 100);
        world.Shooter.ReportFlow(0, hot, 0f, 1.0f);

        float t0 = world.Shooter.FlowHeat(0, hot);
        Assert.True(t0 > 1.0f, $"expected initial Recent+Habit > 1.0, got {t0}");
        Assert.Equal(0f, world.Shooter.FlowHeat(1, hot)); // Team 1 is isolated

        // Advance clock by 45 s (Recent half-life): Recent halves, Habit remains mostly intact.
        frame.Tick = 30 * 46;
        frame.TimeMs = 46_000;
        world.Tick(frame, act);
        float t45 = world.Shooter.FlowHeat(0, hot);
        Assert.InRange(t45, 0.7f, 1.3f);
        Assert.True(t45 < t0);

        // Advance to 300 s (beyond 4 min Habit half-life): heat decays substantially further.
        frame.Tick = 30 * 300;
        frame.TimeMs = 300_000;
        world.Tick(frame, act);
        float t300 = world.Shooter.FlowHeat(0, hot);
        Assert.True(t300 < t45 * 0.6f);
    }

    [Fact]
    public void Objective_flip_dampens_old_habit_heat_so_defenders_face_counter_attacks()
    {
        GridMap map = BuildGrid("flow-flip", 250, points:
        [
            new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(30, 125), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(220, 125), 3f, MathF.PI),
        ]);
        World world = new(1, TestManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 2 });
        world.SetGoals(new GoalsMessage
        {
            Goals =
            [
                new InteractTargetGoal { Id = 1, X = 125, Y = 125, Z = 0, Radius = 3f, OwnerTeam = 1, Progress = 1f },
            ],
        });

        ObserveFrame frame = new();
        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 2, startTick: 1, stepMs: 33);

        // Heavy assault combat heat on the friendly/west side (x=95) BEFORE capture.
        Vector2 assaultSide = new(95, 125);
        for (int i = 0; i < 6; i++)
            world.Shooter.ReportFlow(0, assaultSide, 0f, 1.0f);
        float beforeFlip = world.Shooter.FlowHabitHeat(0, assaultSide);
        Assert.True(beforeFlip > 2f);

        // Team 0 captures objective 1; then counter-attack heat arrives from east (x=175).
        EventBatch flipEvents = new() { Count = 1 };
        flipEvents.Events[0] = new EventRecord { Kind = EventKind.Objective, A = 1, B = 0, Value = 1f };
        world.OnEvents(flipEvents);
        float afterFlip = world.Shooter.FlowHabitHeat(0, assaultSide);
        Assert.True(afterFlip < beforeFlip * 0.25f, $"old assault habit {beforeFlip} was not dampened ({afterFlip})");

        world.Shooter.ReportFlow(0, new Vector2(175, 125), 0f, 1.0f);
        Assert.True(world.Shooter.FlowBearing(0, new Vector3(125, 125, 1.6f), 0f, 100f, out float yaw, out _));
        // East = 0 rad (facing counter-attackers rather than back west toward own spawn).
        Assert.True(MathF.Abs(yaw) < 0.6f, $"expected eastward counter-attack facing (~0 rad), got {yaw:F2}");
    }

    [Fact]
    public void FlowView_cache_isolates_different_z_floors()
    {
        // Build 3D collision mesh with a 6 m tall wall at x = 115, y = 70..130, Z = 0..6 m.
        List<Vector3> verts =
        [
            new(10, 10, 0), new(190, 10, 0), new(190, 190, 0), new(10, 190, 0),
            new(115, 70, 0), new(115, 130, 0), new(115, 130, 6), new(115, 70, 6),
        ];
        List<int> tris =
        [
            0, 1, 2, 0, 2, 3,
            4, 5, 6, 4, 6, 7,
        ];
        TriangleMesh mesh = new([.. verts], [.. tris]);
        byte[] blocked = new byte[100 * 100];
        GridMap map = new("z-floors", 100, 100, 2f, blocked, [], mesh: mesh);

        World world = new(1, TestManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 3 });
        ObserveFrame frame = new();
        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 2, startTick: 1, stepMs: 33);

        world.Shooter.ReportFlow(0, new Vector2(150, 100), z: 0f, weight: 2.0f);

        Span<float> groundSectors = stackalloc float[ShooterModule.FlowSectors];
        bool groundSees = world.Shooter.FlowView(0, new Vector3(95, 100, 1.6f), 0f, 120f, groundSectors);

        Span<float> upperSectors = stackalloc float[ShooterModule.FlowSectors];
        bool upperSees = world.Shooter.FlowView(0, new Vector3(95, 100, 11.6f), 0f, 120f, upperSectors);

        Assert.False(groundSees, "ground floor at Z=1.6 should be blocked by the 6m wall at x=115");
        Assert.True(upperSees, "upper floor at Z=11.6 should see over the 6m wall without inheriting ground cache");
    }

    [Fact]
    public void FlowBearing_respects_weapon_reach_between_marksman_and_rifle()
    {
        GridMap map = BuildGrid("flow-reach", 320);
        Manifest manifest = TestManifest(map);
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 4 });
        world.AddAgent(0, 0); // sniper (id 2, range 150)
        world.AddAgent(1, 0); // rifle (id 1, range 60)

        ObserveFrame frame = new() { EntityCount = 2, AgentCount = 2 };
        frame.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 40, Y = 160, Z = 0, HeldItem = 2 };
        frame.Entities[1] = new EntityRecord { Id = 101, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 40, Y = 164, Z = 0, HeldItem = 1 };
        frame.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter };
        frame.Agents[1] = new AgentRecord { Slot = 1, Entity = 101, ControlMode = ControlMode.FootShooter };

        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 2, startTick: 30, stepMs: 33);

        world.Shooter.ReportFlow(0, new Vector2(180, 160), 0f, 3.0f); // 140 m east of (40, 160)

        float marksmanReach = world.Shooter.AgentFlowReach(world.Agents[0]);
        float rifleReach = world.Shooter.AgentFlowReach(world.Agents[1]);
        Assert.Equal(150f, marksmanReach);
        Assert.Equal(60f, rifleReach);

        // Rifle reach (60 m) must NOT see the 140 m flow report, while 150 m marksman reach DOES see it (~0 rad).
        Assert.False(world.Shooter.FlowBearing(0, new Vector3(40, 164, 1.6f), 0f, rifleReach, out _, out _));
        Assert.True(world.Shooter.FlowBearing(0, new Vector3(40, 160, 1.6f), 0f, marksmanReach, out float yaw, out _));
        Assert.True(MathF.Abs(yaw) < 0.35f);
    }

    [Fact]
    public void Smart_sweep_avoids_wall_staring_and_gates_rear_looks()
    {
        GridMap walled = BuildGrid("sweep-wall", 200, (b, w, cs) => WallRect(b, w, cs, 56f, 102.5f, 66f, 104f));
        World world = new(1, TestManifest(walled), walled, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        world.AddAgent(0, 0);
        world.AddAgent(1, 0);

        ObserveFrame frame = new() { EntityCount = 2, AgentCount = 2 };
        // Agent 0 at (61, 100) facing east toward flow at (120, 100); wall directly west within 2 m (x = 57..59);
        // Agent 1 (teammate) stands behind at (54, 100) within 25 m.
        frame.Entities[0] = new EntityRecord { Id = 10, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 61, Y = 100, Z = 0, Yaw = 0f };
        frame.Entities[1] = new EntityRecord { Id = 11, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 54, Y = 100, Z = 0, Yaw = 0f };
        frame.Agents[0] = new AgentRecord { Slot = 0, Entity = 10, ControlMode = ControlMode.FootShooter };
        frame.Agents[1] = new AgentRecord { Slot = 1, Entity = 11, ControlMode = ControlMode.FootShooter };

        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 2, startTick: 30, stepMs: 33);
        world.Shooter.ReportFlow(0, new Vector2(120, 100), 0f, 3.0f); // enemy flow due east

        Agent a = world.Agents[0];
        EntityRecord me = frame.Entities[0];
        Vector3 eye = new(61, 100, BodyHeights.Usual.Eye);
        int rear = 0, walledGlances = 0;
        for (int i = 0; i < 500; i++)
        {
            float yaw = world.Shooter.PickFlowGlance(a, ref me, new Vector2(61, 100), 0f, 0f, 120f);
            if (MathF.Abs(yaw) > 2f * MathF.PI / 3f)
                rear++;
            if (!world.Nav.WallClearAt(eye, yaw, world.Tuning.Flow.WallClearanceM))
                walledGlances++;
        }
        Assert.True(rear < 25, $"expected < 5% rear glances when teammates guard behind and no rear heat, got {rear}/500");
        Assert.Equal(0, walledGlances);

        // Now remove teammate (open rear), report enemy flow due west (rear > 120 deg), and advance past 5s FlowView cache TTL:
        frame.Entities[1] = frame.Entities[1] with { Flags = EntityFlags.None };
        world.Shooter.ReportFlow(0, new Vector2(30, 100), 0f, 4.0f);
        StepWorld(world, frame, act, ticks: 1, startTick: 240, stepMs: 33);
        int rearOpenCount = 0;
        for (int i = 0; i < 200; i++)
        {
            float yaw = world.Shooter.PickFlowGlance(a, ref me, new Vector2(61, 100), 0f, 0f, 120f);
            if (MathF.Abs(yaw) > 2f * MathF.PI / 3f)
                rearOpenCount++;
        }
        Assert.True(rearOpenCount > 0, "expected rear glances when rear is open and rear flow heat exists");
    }

    [Fact]
    public void Gaze_arbitration_beats_rubberneck_and_blocks_wall_rubbernecks()
    {
        GridMap walled = BuildGrid("rubber-wall", 200, (b, w, cs) => WallRect(b, w, cs, 57f, 90f, 59f, 110f));
        World world = new(1, TestManifest(walled), walled, new BrainOptions { ForceFullFidelity = true, Seed = 6 });
        world.AddAgent(0, 0);

        ObserveFrame frame = new() { EntityCount = 1, AgentCount = 1 };
        // Agent at (61, 100) facing east, 2 m east of the wall at x=57..59.
        frame.Entities[0] = new EntityRecord { Id = 10, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 61, Y = 100, Z = 0, Yaw = 0f };
        frame.Agents[0] = new AgentRecord { Slot = 0, Entity = 10, ControlMode = ControlMode.FootShooter };
        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 2, startTick: 160, stepMs: 33);

        // 1. Verify GazeArbitrator priority ordering: TaskLook (3) beats QuirkGlance (2, Rubberneck's new tier).
        GazeArbitrator arb = default;
        arb.Submit(GazePriority.QuirkGlance, GazeSource.Rubberneck, new Vector3(0, 0, 1));
        arb.Submit(GazePriority.TaskLook, GazeSource.TaskLook, new Vector3(100, 100, 1));
        Assert.Equal(GazeSource.TaskLook, arb.WinningSource);

        // 2. Explosion directly behind the west wall (at x=50, y=100 -> blocked within 3m) must be rejected by wall clearance.
        EventBatch expEvents = new() { Count = 1 };
        expEvents.Events[0] = new EventRecord { Kind = EventKind.Explosion, A = 0, X = 50, Y = 100, Z = 0 };
        world.OnEvents(expEvents);
        StepWorld(world, frame, act, ticks: 2, startTick: 165, stepMs: 33);
        Assert.True(world.Stats.RubberneckWallBlocked >= 1);
    }

    [Fact]
    public void Marksman_overwatch_prefers_flow_sight_and_prone_when_clear()
    {
        GridMap withVantages = BuildGrid("ow-vantages", 240,
            (b, w, cs) => WallRect(b, w, cs, 64f, 174f, 66f, 186f),
            [
                new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(30, 120), 3f, 0f),
                new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(210, 120), 3f, MathF.PI),
                new MapPoint(MapPointKind.Vantage, 255, 10, new Vector2(80, 120), 3f, 0f), // open clear view of flow at x=180
                new MapPoint(MapPointKind.Vantage, 255, 11, new Vector2(60, 180), 3f, 0f), // walled east by x=64..66
            ]);

        World world = new(1, TestManifest(withVantages), withVantages, new BrainOptions { ForceFullFidelity = true, Seed = 7 });
        world.AddAgent(0, 0);
        ObserveFrame frame = new() { EntityCount = 1, AgentCount = 1 };
        frame.Entities[0] = new EntityRecord { Id = 10, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 60, Y = 120, Z = 0, HeldItem = 2 };
        frame.Agents[0] = new AgentRecord { Slot = 0, Entity = 10, ControlMode = ControlMode.FootShooter };

        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 2, startTick: 30, stepMs: 33);
        world.Agents[0].Gear = new GearState { Kit = new KitProfile(KitRole.Marksman, 150f, 1.5f, 0.8f, 0.7f, 0.8f, true) };
        world.Shooter.ReportFlow(0, new Vector2(180, 120), 0f, 4.0f); // 100 m east from (80, 120) -> inside [60..150] m!

        Agent a = world.Agents[0];
        float openScore = world.Shooter.OverwatchSpotScore(a, new Vector3(80, 120, 0));
        float walledScore = world.Shooter.OverwatchSpotScore(a, new Vector3(60, 180, 0));
        Assert.True(openScore > walledScore * 2f, $"expected open overwatch spot ({openScore:F2}) to beat walled spot ({walledScore:F2})");

        // Verify ApplyOverwatchStance picks Prone on open lane.
        a.Intent = default;
        world.Shooter.ApplyOverwatchStance(a, new Vector2(80, 120), 0f, 0f);
        Assert.True(a.Intent.Prone, "marksman on clear overwatch lane should drop prone");
    }

    [Fact]
    public void Unreachable_mount_stalls_ban_gun_and_no_route_objective_falls_back()
    {
        // Build two disconnected rooms separated by an impassable wall at x = 60.
        GridMap split = BuildGrid("split-rooms", 128, (b, w, cs) => WallRect(b, w, cs, 59f, 2f, 61f, 126f));

        Manifest manifest = TestManifest(split);
        manifest.Vehicles.Add(new VehicleSpec
        {
            Id = 0,
            Class = "emplacement",
            Moves = false,
            Health = 200,
            ReachM = 3f,
            Seats = [new SeatSpec { Role = "gunner", Mode = "turret", Gun = 0 }],
            Guns = [new GunSpec { Items = [1] }],
        });
        World world = new(1, manifest, split, new BrainOptions { ForceFullFidelity = true, Seed = 8 });
        world.AddAgent(0, 0);
        world.AddAgent(1, 0);
        world.SetGoals(new GoalsMessage
        {
            Goals = [new InteractTargetGoal { Id = 1, X = 100, Y = 64, Z = 0, Radius = 3f, OwnerTeam = 1 }],
        });

        ObserveFrame frame = new() { EntityCount = 3, AgentCount = 2 };
        // Vehicle just past thin wall at (62, 30); Agent 0 on west side at (56, 30) with reachable stand (58, 30) outside ReachM=3;
        // Agent 1 at (30, 64) trapped trying to reach objective across the wall.
        frame.Entities[0] = new EntityRecord { Id = 500, Kind = EntityKind.Vehicle, Appearance = 0, Team = 0, Flags = EntityFlags.Alive, X = 62, Y = 30, Z = 0, Health = 254 };
        frame.Entities[1] = new EntityRecord { Id = 10, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 56, Y = 30, Z = 0 };
        frame.Entities[2] = new EntityRecord { Id = 11, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 30, Y = 64, Z = 0 };
        frame.Agents[0] = new AgentRecord { Slot = 0, Entity = 10, ControlMode = ControlMode.FootShooter };
        frame.Agents[1] = new AgentRecord { Slot = 1, Entity = 11, ControlMode = ControlMode.FootShooter };

        ActFrame act = new();
        StepWorld(world, frame, act, ticks: 2, startTick: 30, stepMs: 33);

        Agent mountBot = world.Agents[0];
        mountBot.Goal = Goal.Mount;
        mountBot.Vehicle.MountVehicle = 500;
        mountBot.Vehicle.MountSeat = 0;
        mountBot.Vehicle.MountStand = new Vector2(58, 30);
        mountBot.Vehicle.MountStandZ = 0f;
        mountBot.Vehicle.MountSince = world.Now;
        mountBot.NeedsDecision = false;
        mountBot.Vehicle.MountBestDist = float.MaxValue;
        mountBot.Vehicle.MountBestAt = world.Now;

        // Advance time by 9 seconds without moving Agent 0 closer to vehicle 500: stall timeout fires!
        for (int t = 1; t <= 9 * 30; t++)
        {
            mountBot.NeedsDecision = false;
            frame.Tick = (uint)(30 + t);
            frame.TimeMs = frame.Tick * 33;
            world.Tick(frame, act);
            if (world.Stats.MountStalls >= 1)
                break;
        }
        Assert.True(world.Stats.MountStalls >= 1, "expected unreachable Mount to stall out and ban the vehicle");
        Assert.Equal(500u, mountBot.Vehicle.LeftVehicle);
        Assert.NotEqual(Goal.Mount, mountBot.Goal);

        // Agent 1 on Goal.Objective with no route across split wall falls back instead of staying permanently wedged.
        Agent stuckObj = world.Agents[1];
        Assert.True(stuckObj.Objectives.NoRouteObjectiveSite >= 0 || stuckObj.Goal != Goal.Objective);
    }

    [Fact]
    public async Task Block19_flow_heat_recorded_and_streamed_to_live_inspector()
    {
        string recDir = Path.Combine(Path.GetTempPath(), $"bb-flow-rec-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(recDir);
        try
        {
            using LiveInspector inspector = new(IPAddress.Loopback, 0);
            inspector.Start();
            GridMap map = BuildGrid("flow-rec", 160);
            LiveFeed feed = inspector.Open(1, "flow-test", "0", map.Id);
            World world = new(1, TestManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 9, RecordDirectory = recDir, Live = feed });
            world.Shooter.ReportFlow(0, new Vector2(120, 80), 0f, 3.0f);

            ObserveFrame frame = new();
            ActFrame act = new();
            // Advance past RecordIntervalS (5 s) so UpdateFlow emits block 19.
            for (int sec = 0; sec <= 7; sec++)
            {
                frame.Tick = (uint)(sec * 30);
                frame.TimeMs = (uint)(sec * 1000);
                world.Tick(frame, act);
            }
            string recPath = world.RecordingPath!;
            world.Close();

            byte[] gz = await File.ReadAllBytesAsync(recPath, TestContext.Current.CancellationToken);
            using GZipStream ds = new(new MemoryStream(gz), CompressionMode.Decompress);
            using MemoryStream ms = new();
            await ds.CopyToAsync(ms, TestContext.Current.CancellationToken);
            byte[] raw = ms.ToArray();

            int hlen = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8));
            int o = 12 + hlen + map.Width * map.Height;
            bool sawFlowBlock = false;
            while (o + 5 <= raw.Length)
            {
                byte kind = raw[o];
                int len = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(o + 1));
                if (kind == 19)
                {
                    using JsonDocument doc = JsonDocument.Parse(raw.AsSpan(o + 5, len).ToArray());
                    Assert.True(doc.RootElement.TryGetProperty("cell_m", out _));
                    Assert.True(doc.RootElement.TryGetProperty("teams", out JsonElement teams));
                    Assert.True(teams.GetArrayLength() >= 1);
                    sawFlowBlock = true;
                    break;
                }
                o += 5 + len;
            }
            Assert.True(sawFlowBlock, "expected block 19 (flow) in recording");
        }
        finally
        {
            if (Directory.Exists(recDir))
                Directory.Delete(recDir, recursive: true);
        }
    }
}
