using BotBrain.BodyKit;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class BugfixRegressionTests
{
    private static Manifest FootAndDriveManifest(GridMap map, bool includeFoot = true, bool includeDrive = true)
    {
        Manifest manifest = new()
        {
            Title = "test",
            Build = "1",
            TickHz = 30,
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            GoalKinds = [GoalKinds.InteractTarget],
        };
        if (includeFoot)
        {
            manifest.SetControl(new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                Actions = ["fire", "sprint", "reload", "interact"],
                Look = new LookSpec(),
                Move = new MoveSpec(),
            });
        }
        if (includeDrive)
        {
            manifest.SetControl(new ControlContract
            {
                ModeId = (byte)ControlMode.Drive, Name = "drive", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None,
                Actions = [],
                Look = new LookSpec(),
                Move = new MoveSpec(),
            });
            manifest.Vehicles.Add(new VehicleSpec
            {
                Id = 0,
                Class = "wheeled",
                Moves = true,
                Health = 200,
                ReachM = 4.5f,
                Seats = [new SeatSpec { Role = "driver", Mode = "drive", Shielded = true }],
                Drive = new DriveSpec(),
            });
        }
        return manifest;
    }

    private static List<ulong> PersonaSeeds(Func<Persona, bool> pick, int slot, int want)
    {
        List<ulong> seeds = [];
        for (ulong s = 1; s < 20000 && seeds.Count < want; s++)
            if (pick(Persona.Generate(s * 1000003UL + (ulong)slot * 7919UL + 17)))
                seeds.Add(s);
        return seeds;
    }

    private static MindSystem.RelationEdge EdgeWith(Agent a, uint entity)
    {
        for (int i = 0; i < a.Social.EdgeCount; i++)
            if (a.Social.Edges[i].Entity == entity)
                return a.Social.Edges[i];
        return new MindSystem.RelationEdge { Entity = entity };
    }

    // ---- Continuous Awareness Accumulator ----

    [Fact]
    public void Peripheral_enemy_closing_and_firing_at_centre_is_spotted_rapidly_on_foot()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        ulong seed = PersonaSeeds(p => p.Reaction is > 0.18f and < 0.30f && p.NoticeScale is > 0.9f and < 1.15f, 0, 1)[0];
        World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        Agent bot = world.Agents.FirstOrDefault() ?? AddBot(world, 0, 0);

        ObserveFrame observe = new() { EntityCount = 2, AgentCount = 1 };
        ActFrame act = new();
        EventBatch events = new();
        float botZ = map.GroundAt(new Vector2(20, 64));

        // Phase 1: enemy starts at 40 m, 35 degrees off-center for 6 ticks (0.2 s).
        float angle = 35f * MathF.PI / 180f;
        Vector2 farPos = new(20 + 40f * MathF.Cos(angle), 64 + 40f * MathF.Sin(angle));
        float farZ = map.GroundAt(farPos);
        for (int t = 0; t < 6; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 64, Z = botZ, Yaw = 0, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = farPos.X, Y = farPos.Y, Z = farZ, Health = 100 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);
        }

        int slot = Array.FindIndex(bot.Perception.Tracks, k => k.State != TrackState.Free && k.Entity == 2);
        Assert.True(slot >= 0);
        Assert.Equal(TrackState.Noticing, bot.Perception.Tracks[slot].State);
        Assert.True(bot.Perception.Tracks[slot].Awareness > 0f && bot.Perception.Tracks[slot].Awareness < 0.5f,
            $"expected partial peripheral awareness, got {bot.Perception.Tracks[slot].Awareness}");

        // Phase 2: enemy closes to 10 m dead-center and opens fire.
        Vector2 nearPos = new(30, 64);
        float nearZ = map.GroundAt(nearPos);
        int visibleAtTick = -1;
        for (int t = 6; t < 30; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 64, Z = botZ, Yaw = 0, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | EntityFlags.Firing, X = nearPos.X, Y = nearPos.Y, Z = nearZ, Health = 100 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            events.Count = 0;
            events.Tick = (uint)t;
            events.Add(new EventRecord { Kind = EventKind.Shot, A = 2, X = nearPos.X, Y = nearPos.Y, Z = nearZ + 1.6f });
            world.OnEvents(events);
            world.Tick(observe, act);
            int idx = Array.FindIndex(bot.Perception.Tracks, k => k.State == TrackState.Visible && k.Entity == 2);
            if (idx >= 0)
            {
                visibleAtTick = t;
                break;
            }
        }

        Assert.True(visibleAtTick >= 6 && visibleAtTick - 6 <= 18,
            $"expected rapid on-foot detection after enemy moved to 10 m center and fired, took {(visibleAtTick - 6) / 30f:F2} s (tick {visibleAtTick})");
    }

    [Fact]
    public void Brief_100ms_occlusion_during_noticing_does_not_reset_awareness()
    {
        // 64x64 map with a 2x2 pillar at (25..26, 21..22) blocking (20,20) -> (35,23) (inside FOV ~11.3°).
        const int size = 64;
        byte[] blocked = new byte[size * size];
        for (int y = 21; y <= 22; y++)
            for (int x = 25; x <= 26; x++)
                blocked[y * size + x] = 1;
        GridMap map = new("pillar", size, size, 1f, blocked, []);
        Assert.False(map.LineOfSight(new Vector2(20, 20), new Vector2(35, 23)));
        Assert.True(map.LineOfSight(new Vector2(20, 20), new Vector2(35, 20)));

        ulong seed = PersonaSeeds(p => p.Reaction is > 0.20f and < 0.30f, 0, 1)[0];
        World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        Agent bot = AddBot(world, 0, 0);

        ObserveFrame observe = new() { EntityCount = 2, AgentCount = 1 };
        ActFrame act = new();
        int t = 0;
        float awarenessBeforeOcclusion = 0f;
        // Build partial awareness while enemy is visible at (35, 20).
        for (; t < 30; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 20, Z = 0, Yaw = 0, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 35, Y = 20, Z = 0, Health = 100 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);
            int s = Array.FindIndex(bot.Perception.Tracks, k => k.State == TrackState.Noticing && k.Entity == 2);
            if (s >= 0 && bot.Perception.Tracks[s].Awareness >= 0.25f)
            {
                awarenessBeforeOcclusion = bot.Perception.Tracks[s].Awareness;
                t++;
                break;
            }
        }
        Assert.True(awarenessBeforeOcclusion >= 0.25f);

        // Occlude for 1 perception beat (3 ticks = 100 ms at 30 Hz) behind the pillar at (35, 23) inside FOV.
        for (int k = 0; k < 3; k++, t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 20, Z = 0, Yaw = 0, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 35, Y = 23, Z = 0, Health = 100 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);
        }

        int slot = Array.FindIndex(bot.Perception.Tracks, k => k.Entity == 2 && k.State != TrackState.Free);
        Assert.True(slot >= 0, "brief 100 ms occlusion freed the Noticing track");
        Assert.Equal(TrackState.Noticing, bot.Perception.Tracks[slot].State);
        Assert.True(bot.Perception.Tracks[slot].Awareness > awarenessBeforeOcclusion * 0.85f,
            $"awareness dropped too fast during 100 ms blink: {awarenessBeforeOcclusion:F3} -> {bot.Perception.Tracks[slot].Awareness:F3}");
    }

    [Fact]
    public void Close_threat_firing_or_sprinting_within_8m_in_front_is_spotted_rapidly()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        ulong seed = PersonaSeeds(p => p.Reaction is > 0.20f and < 0.26f && p.NoticeScale is > 0.95f and < 1.05f, 0, 1)[0];

        int TicksToSpot(float distance, EntityFlags extraFlags, float vx = 0f)
        {
            World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            Agent bot = AddBot(world, 0, 0);
            ObserveFrame observe = new() { EntityCount = 2, AgentCount = 1 };
            ActFrame act = new();
            float z = map.GroundAt(new Vector2(20, 64));
            for (int t = 0; t < 60; t++)
            {
                observe.Tick = (uint)t;
                observe.TimeMs = (uint)(t * 1000 / 30);
                observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 64, Z = z, Yaw = 0, Health = 100 };
                observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | extraFlags, X = 20 + distance, Y = 64, Z = z, Vx = vx, Health = 100 };
                observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
                world.Tick(observe, act);
                if (bot.Perception.Tracks.Any(k => k.State == TrackState.Visible && k.Entity == 2))
                    return t;
            }
            return -1;
        }

        int firingClose = TicksToSpot(6f, EntityFlags.Firing);
        int sprintingClose = TicksToSpot(6f, EntityFlags.Sprinting, vx: 6f);
        int proneFar = TicksToSpot(70f, EntityFlags.Prone);

        Assert.InRange(firingClose, 0, 9);
        Assert.InRange(sprintingClose, 0, 12);
        Assert.True(proneFar < 0 || proneFar > 45, $"distant stationary prone player spotted too fast at tick {proneFar}");
    }

    // ---- Accept "drive" in BrainServer.Open() & Relax Mode Gate ----

    [Fact]
    public void BrainServer_accepts_drive_control_mode_over_tcp()
    {
        GridMap map = MapGenerator.Generate(3, 64, buildings: false);
        MemoryMapStore store = new();
        store.Add(map);
        using BrainServer server = new(store, new BrainOptions());
        int port = server.Start(IPAddress.Loopback, 0);

        using TcpClient client = new("127.0.0.1", port);
        using FrameStream frames = new(client.GetStream());
        frames.WriteJson(MessageType.Hello, FootAndDriveManifest(map, includeFoot: true, includeDrive: true));
        Assert.True(frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload));
        Assert.Equal(MessageType.Welcome, type);
        Welcome welcome = Json.Decode<Welcome>(payload.Span);
        Assert.True(welcome.MapLoaded);
        Assert.Contains("control_mode:foot_shooter", welcome.Accepted);
        Assert.Contains("control_mode:drive", welcome.Accepted);
        Assert.DoesNotContain("control_mode:drive", welcome.Rejected);
        frames.Write(MessageType.Bye, []);
    }

    [Fact]
    public void World_opens_with_drive_only_manifest_without_throwing()
    {
        GridMap map = MapGenerator.Generate(3, 64, buildings: false);
        Manifest driveOnly = FootAndDriveManifest(map, includeFoot: false, includeDrive: true);

        MemoryMapStore store = new();
        store.Add(map);
        using BrainServer server = new(store, new BrainOptions());
        int port = server.Start(IPAddress.Loopback, 0);
        using TcpClient client = new("127.0.0.1", port);
        using FrameStream frames = new(client.GetStream());
        frames.WriteJson(MessageType.Hello, driveOnly);
        Assert.True(frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload));
        Assert.Equal(MessageType.Welcome, type);
        Welcome welcome = Json.Decode<Welcome>(payload.Span);
        Assert.True(welcome.MapLoaded);
        Assert.Contains("control_mode:drive", welcome.Accepted);
        Assert.DoesNotContain("control_mode:drive", welcome.Rejected);
        frames.Write(MessageType.Bye, []);

        World world = new(1, driveOnly, map, new BrainOptions { ForceFullFidelity = true });
        Agent bot = AddBot(world, 0, 0);
        ObserveFrame observe = new() { Tick = 1, TimeMs = 33, EntityCount = 2, AgentCount = 1 };
        observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.InSeat, Parent = 10, Seat = 0, X = 20, Y = 20 };
        observe.Entities[1] = new EntityRecord { Id = 10, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, Appearance = 0, X = 20, Y = 20 };
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.Drive };
        ActFrame act = new();
        world.Tick(observe, act);
        Assert.Equal(ControlMode.Drive, bot.Vehicle.Mode);
        world.Close();
    }

    // ---- Entity Table Eviction & Outnumbered() Bug Fix ----

    [Fact]
    public void Transient_projectiles_are_evicted_keeping_entity_table_bounded()
    {
        GridMap map = MapGenerator.Generate(3, 64, buildings: false);
        World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true });
        Agent bot = AddBot(world, 0, 0);

        ObserveFrame observe = new();
        ActFrame act = new();
        uint nextProjId = 1000;
        // 20 seconds at 30 Hz: spawn 100 transient projectiles every second (2,000 total).
        for (int t = 0; t < 20 * 30; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            observe.EntityCount = 2;
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 20, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 40, Y = 20, Health = 100 };
            if (t % 30 == 0)
            {
                if (observe.Entities.Length < 102)
                    observe.Entities = new EntityRecord[128];
                for (int p = 0; p < 100; p++)
                    observe.Entities[observe.EntityCount++] = new EntityRecord { Id = nextProjId++, Kind = EntityKind.Projectile, Team = 0, X = 25, Y = 20 };
            }
            observe.AgentCount = 1;
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);
        }

        // Wait past EntityEvictSeconds with only the 2 players reported.
        for (int t = 20 * 30; t < 27 * 30; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            observe.EntityCount = 2;
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 20, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 40, Y = 20, Health = 100 };
            observe.AgentCount = 1;
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);
        }

        Assert.Equal(2, world.EntityCount);
        Assert.True(bot.EntityIndex is >= 0 and < 2);
        Assert.Equal(0, world.Stats.Faults);
        world.Close();
    }

    [Fact]
    public void Outnumbered_ignores_friendly_vehicles_projectiles_deployables_and_stale_entities()
    {
        GridMap map = MapGenerator.Generate(3, 64, buildings: false);
        World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true });
        Agent bot = AddBot(world, 0, 0);

        ObserveFrame observe = new() { AgentCount = 1 };
        observe.Entities = new EntityRecord[16];
        ActFrame act = new();

        // Tick 0 includes a stale friendly player (id 13) that disappears on later ticks.
        float botZ = map.GroundAt(new Vector2(30, 30));
        float enemyZ1 = map.GroundAt(new Vector2(38, 30));
        float enemyZ2 = map.GroundAt(new Vector2(38, 32));
        float allyZ = map.GroundAt(new Vector2(32, 30));
        for (int t = 0; t < 90; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            int n = 0;
            observe.Entities[n++] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 30, Y = 30, Z = botZ, Yaw = 0, Health = 100 };
            observe.Entities[n++] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 38, Y = 30, Z = enemyZ1, Health = 100 };
            observe.Entities[n++] = new EntityRecord { Id = 3, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 38, Y = 32, Z = enemyZ2, Health = 100 };
            observe.Entities[n++] = new EntityRecord { Id = 10, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, Appearance = 0, X = 31, Y = 30, Z = botZ };
            observe.Entities[n++] = new EntityRecord { Id = 11, Kind = EntityKind.Projectile, Team = 0, Flags = EntityFlags.Alive, X = 31, Y = 31, Z = botZ };
            observe.Entities[n++] = new EntityRecord { Id = 12, Kind = EntityKind.Deployable, Team = 0, Flags = EntityFlags.Alive, X = 32, Y = 30, Z = allyZ };
            if (t == 0)
                observe.Entities[n++] = new EntityRecord { Id = 13, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 31, Y = 29, Z = botZ, Health = 100 };
            observe.EntityCount = n;
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);
        }

        Assert.True(bot.Perception.Tracks.Count(k => k.State == TrackState.Visible) >= 2, "bot did not spot both enemies");
        Assert.True(world.Shooter.Outnumbered(bot), "Outnumbered counted non-player or stale entities as nearby teammates");

        // Now report a live friendly player within 15 m on the current tick: 2 enemies vs 2 allies -> not outnumbered.
        observe.Tick = 90;
        observe.TimeMs = 90 * 1000 / 30;
        observe.EntityCount = 4;
        observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 30, Y = 30, Z = botZ, Yaw = 0, Health = 100 };
        observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 38, Y = 30, Z = enemyZ1, Health = 100 };
        observe.Entities[2] = new EntityRecord { Id = 3, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 38, Y = 32, Z = enemyZ2, Health = 100 };
        observe.Entities[3] = new EntityRecord { Id = 14, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 32, Y = 30, Z = allyZ, Health = 100 };
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
        world.Tick(observe, act);

        Assert.False(world.Shooter.Outnumbered(bot));
        world.Close();
    }

    // ---- Safe Lifecycle for Background Driving Jobs ----

    [Fact]
    public async Task Closing_world_while_drive_job_is_running_completes_cleanly()
    {
        GridMap map = MapGenerator.Generate(5, 256, buildings: false);
        World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true });
        world.SetGoals(new GoalsMessage
        {
            Goals = [new InteractTargetGoal { Id = 0, X = 236, Y = 128, Z = map.GroundAt(new Vector2(236, 128)), Radius = 2.5f, OwnerTeam = 255 }],
        });
        Agent bot = AddBot(world, 0, 0);

        ObserveFrame observe = new() { EntityCount = 2, AgentCount = 1 };
        ActFrame act = new();
        float z = map.GroundAt(new Vector2(24, 128));
        // Step past the 0.5 s settle window in DecideDriving so RequestDrive launches a background DriveJob.
        for (int t = 0; t <= 20; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.InSeat, Parent = 10, Seat = 0, X = 24, Y = 128, Z = z, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 10, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, Appearance = 0, X = 24, Y = 128, Z = z, Health = 200 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.Drive };
            world.Tick(observe, act);
        }

        Task<DrivePlan?>? launched = bot.Vehicle.DriveJob;
        Stopwatch sw = Stopwatch.StartNew();
        world.Close();
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"World.Close took {sw.ElapsedMilliseconds} ms");
        if (launched is not null)
        {
            try
            {
                await launched.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            Assert.False(launched.IsFaulted);
        }
    }

    [Fact]
    public void CollectDrive_does_not_block_tick_thread_when_job_is_pending()
    {
        GridMap map = MapGenerator.Generate(5, 128, buildings: false);
        World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true });
        Agent bot = AddBot(world, 0, 0);

        ObserveFrame observe = new() { Tick = 1, TimeMs = 33, EntityCount = 2, AgentCount = 1 };
        observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.InSeat, Parent = 10, Seat = 0, X = 24, Y = 64, Health = 100 };
        observe.Entities[1] = new EntityRecord { Id = 10, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, Appearance = 0, X = 24, Y = 64, Health = 200 };
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.Drive };
        ActFrame act = new();
        world.Tick(observe, act);

        // Attach a pending job whose DriveJobTick has already passed.
        TaskCompletionSource<DrivePlan?> tcs = new();
        bot.Vehicle.DriveJob = tcs.Task;
        bot.Vehicle.DriveJobTick = 2;
        bot.Vehicle.DriveJobStartedAt = Stopwatch.GetTimestamp();
        bot.Vehicle.DriveJobReroute = false;

        observe.Tick = 5;
        observe.TimeMs = 166;
        Stopwatch sw = Stopwatch.StartNew();
        world.Tick(observe, act);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 100, $"Tick blocked for {sw.ElapsedMilliseconds} ms on pending DriveJob");
        Assert.Same(tcs.Task, bot.Vehicle.DriveJob);
        Assert.False(bot.Vehicle.HasDrivePark);

        // Complete the job and verify the next tick collects it cleanly.
        Vector3 park = new(90, 64, map.GroundAt(new Vector2(90, 64)));
        tcs.SetResult(new DrivePlan(0, park, [new Vector3(50, 64, 0), park]));
        observe.Tick = 6;
        observe.TimeMs = 200;
        world.Tick(observe, act);

        Assert.Null(bot.Vehicle.DriveJob);
        Assert.True(bot.Vehicle.HasDrivePark);
        Assert.Equal(1, world.Stats.DrivesPlanned);
        world.Close();
    }

    // ---- Part E: MindSystem.Relations.cs Bug Fixes ----

    [Fact]
    public void High_composure_bots_forgive_anger_strictly_faster_than_low_composure_bots()
    {
        ulong highSeed = PersonaSeeds(p => p.Composure > 1.2f, 0, 1)[0];
        ulong lowSeed = PersonaSeeds(p => p.Composure < -0.5f, 0, 1)[0];

        float DecayTo(ulong seed)
        {
            GridMap map = MapGenerator.Generate(3, 300, buildings: false);
            World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            Agent bot = AddBot(world, 0, 0);
            ObserveFrame observe = new() { EntityCount = 2, AgentCount = 1 };
            ActFrame act = new();
            // Step once at t=0, seed an edge past FadeGrace, then advance 60 s apart (> TogetherReach = 40 m).
            observe.Tick = 0;
            observe.TimeMs = 0;
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 30, Y = 150, Health = 100 };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 280, Y = 150, Health = 100 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);

            bot.Social.Edges[0] = new MindSystem.RelationEdge { Entity = 2, Anger = 0.8f, Touched = 0, Faded = 16 };
            bot.Social.EdgeCount = 1;

            for (int sec = 16; sec <= 76; sec++)
            {
                observe.Tick = (uint)sec;
                observe.TimeMs = (uint)(sec * 1000);
                world.Tick(observe, act);
            }
            float anger = EdgeWith(bot, 2).Anger;
            world.Close();
            return anger;
        }

        float highComposureAnger = DecayTo(highSeed);
        float lowComposureAnger = DecayTo(lowSeed);
        Assert.True(highComposureAnger < lowComposureAnger - 0.02f,
            $"expected high-Composure anger ({highComposureAnger:F3}) to decay strictly faster than low-Composure anger ({lowComposureAnger:F3})");
    }

    [Fact]
    public void First_death_sets_KilledMe_to_1_and_second_death_adds_AngerRepeat()
    {
        ulong seed = PersonaSeeds(p => p.Grudge < 0.2f && p.Composure > 0.8f, 0, 1)[0];
        GridMap map = MapGenerator.Generate(3, 300, buildings: false);
        World world = new(1, FootAndDriveManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        Agent bot = AddBot(world, 0, 0);
        ObserveFrame observe = new() { EntityCount = 2, AgentCount = 1 };
        ActFrame act = new();
        EventBatch events = new();
        uint tick = 0;

        void Step(bool botAlive, bool damage = false, bool death = false)
        {
            events.Count = 0;
            events.Tick = tick;
            if (damage)
                events.Add(new EventRecord { Kind = EventKind.Damage, A = 1, B = 2 });
            if (death)
                events.Add(new EventRecord { Kind = EventKind.Death, A = 1, B = 2, C = 1 });
            if (events.Count > 0)
                world.OnEvents(events);
            observe.Tick = tick;
            observe.TimeMs = tick * 1000 / 30;
            observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = botAlive ? EntityFlags.Alive : 0, X = 30, Y = 150, Health = (byte)(botAlive ? 100 : 0) };
            observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 280, Y = 150, Health = 100 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world.Tick(observe, act);
            tick++;
        }

        Step(true);
        // First death: damage then dead.
        Step(true, damage: true);
        Step(false, death: true);
        MindSystem.RelationEdge afterFirst = EdgeWith(bot, 2);
        Assert.Equal(1, afterFirst.KilledMe);
        float delta1 = afterFirst.Anger;
        Assert.True(delta1 > 0.1f && delta1 < 0.5f, $"unexpected first-death anger {delta1}");

        // Respawn, then second death within FadeGrace so no decay intervenes.
        Step(true);
        float beforeSecond = EdgeWith(bot, 2).Anger;
        Step(true, damage: true);
        Step(false, death: true);
        MindSystem.RelationEdge afterSecond = EdgeWith(bot, 2);
        Assert.Equal(2, afterSecond.KilledMe);
        float delta2 = afterSecond.Anger - beforeSecond;
        Assert.True(delta2 > delta1 + 0.05f,
            $"expected second death to add AngerRepeat (delta1={delta1:F3}, delta2={delta2:F3})");
        world.Close();
    }

    // ---- Part F: Protocol Hygiene ----

    [Fact]
    public void SeatTake_carries_PartyId_and_LoneWolf_over_TCP()
    {
        GridMap map = MapGenerator.Generate(5, 128, buildings: false);
        // Find a seed whose first 12 bots include both a party (>=2 members) and a lone wolf.
        ulong chosenSeed = 0;
        for (ulong seed = 1; seed <= 100; seed++)
        {
            World probe = new(1, FootAndDriveManifest(map), map, new BrainOptions { Seed = seed });
            for (int i = 0; i < 12; i++)
                probe.AddAgent(i, i % 2);
            bool hasParty = probe.Agents.Any(a => a.Social.Party >= 0);
            bool hasWolf = probe.Agents.Any(a => a.Social.LoneWolf);
            probe.Close();
            if (hasParty && hasWolf)
            {
                chosenSeed = seed;
                break;
            }
        }
        Assert.NotEqual(0UL, chosenSeed);

        MemoryMapStore store = new();
        store.Add(map);
        using BrainServer server = new(store, new BrainOptions { Seed = chosenSeed });
        World? world = null;
        ManualResetEventSlim gotWorld = new(false);
        server.WorldClosed += w =>
        {
            world = w;
            gotWorld.Set();
        };
        int port = server.Start(IPAddress.Loopback, 0);

        List<SeatTake> takes = [];
        using (TcpClient client = new())
        {
            client.Connect(IPAddress.Loopback, port);
            using FrameStream frames = new(client.GetStream());
            frames.WriteJson(MessageType.Hello, FootAndDriveManifest(map));
            Assert.True(frames.Read(out MessageType type, out _));
            Assert.Equal(MessageType.Welcome, type);

            List<SeatInfo> seats = [.. Enumerable.Range(0, 12).Select(i => new SeatInfo { Slot = i, Team = i % 2 })];
            frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = seats });
            for (int i = 0; i < seats.Count; i++)
            {
                Assert.True(frames.Read(out type, out ReadOnlyMemory<byte> payload));
                Assert.Equal(MessageType.SeatTake, type);
                takes.Add(Json.Decode<SeatTake>(payload.Span));
            }
            frames.Write(MessageType.Bye, []);
        }

        Assert.True(gotWorld.Wait(5000, TestContext.Current.CancellationToken));
        Assert.NotNull(world);
        Assert.Contains(takes, t => t.PartyId is >= 0);
        Assert.Contains(takes, t => t.LoneWolf == true);
        foreach (SeatTake t in takes)
        {
            Agent a = world!.Agents.First(x => x.Slot == t.Slot);
            Assert.Equal(a.Social.Party >= 0 ? a.Social.Party : (int?)null, t.PartyId);
            Assert.Equal(a.Social.LoneWolf ? true : (bool?)null, t.LoneWolf);
        }
    }

    [Fact]
    public void Players_message_updates_World_and_records_block_14_without_duplicates()
    {
        string recDir = Path.Combine(Path.GetTempPath(), $"bb-partf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(recDir);
        try
        {
            GridMap map = MapGenerator.Generate(5, 128, buildings: false);
            MemoryMapStore store = new();
            store.Add(map);
            using BrainServer server = new(store, new BrainOptions { RecordDirectory = recDir });
            World? closedWorld = null;
            ManualResetEventSlim closed = new(false);
            server.WorldClosed += w =>
            {
                closedWorld = w;
                closed.Set();
            };
            int port = server.Start(IPAddress.Loopback, 0);

            using (TcpClient client = new())
            {
                client.Connect(IPAddress.Loopback, port);
                using FrameStream frames = new(client.GetStream());
                frames.WriteJson(MessageType.Hello, FootAndDriveManifest(map));
                Assert.True(frames.Read(out MessageType type, out _));
                Assert.Equal(MessageType.Welcome, type);

                // Initial player metadata
                frames.WriteJson(MessageType.Players, new PlayersMessage
                {
                    Players = [new PlayerInfo { Entity = 7, Name = "  Alice  ", AccountId = " acc-42 ", Team = 0 }],
                });
                // Duplicate payload must not emit a second recording block
                frames.WriteJson(MessageType.Players, new PlayersMessage
                {
                    Players = [new PlayerInfo { Entity = 7, Name = "Alice", AccountId = "acc-42", Team = 0 }],
                });
                // Team swap / rename emits an updated block
                frames.WriteJson(MessageType.Players, new PlayersMessage
                {
                    Players = [new PlayerInfo { Entity = 7, Name = "Alice", AccountId = "acc-42", Team = 1 }],
                });
                frames.Write(MessageType.Bye, []);
            }

            Assert.True(closed.Wait(5000, TestContext.Current.CancellationToken));
            Assert.NotNull(closedWorld);
            Assert.True(closedWorld!.TryGetPlayer(7, out PlayerIdentity player));
            Assert.Equal("Alice", player.Name);
            Assert.Equal("acc-42", player.AccountId);
            Assert.Equal(1, player.Team);

            Assert.NotNull(closedWorld.RecordingPath);
            using FileStream fs = File.OpenRead(closedWorld.RecordingPath!);
            using GZipStream gz = new(fs, CompressionMode.Decompress);
            using MemoryStream ms = new();
            gz.CopyTo(ms);
            byte[] bytes = ms.ToArray();

            int offset = 0;
            Assert.Equal("BBRC", System.Text.Encoding.ASCII.GetString(bytes, offset, 4));
            offset += 8;
            int headerLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
            offset += 4 + headerLen;
            offset += map.Width * map.Height;

            List<JsonElement> playerBlocks = [];
            while (offset + 5 <= bytes.Length)
            {
                byte kind = bytes[offset];
                int len = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 1, 4));
                offset += 5;
                if (kind == 14)
                    playerBlocks.Add(JsonDocument.Parse(bytes.AsMemory(offset, len)).RootElement);
                offset += len;
            }

            Assert.Equal(2, playerBlocks.Count);
            Assert.Equal(7u, playerBlocks[0].GetProperty("entity").GetUInt32());
            Assert.Equal("Alice", playerBlocks[0].GetProperty("name").GetString());
            Assert.Equal("acc-42", playerBlocks[0].GetProperty("account_id").GetString());
            Assert.Equal(0, playerBlocks[0].GetProperty("team").GetInt32());
            Assert.Equal(1, playerBlocks[1].GetProperty("team").GetInt32());
        }
        finally
        {
            if (Directory.Exists(recDir))
                Directory.Delete(recDir, recursive: true);
        }
    }

    [Fact]
    public void CommandKind_distinguishes_high_item_ids_abilities_and_seats()
    {
        GridMap map = MapGenerator.Generate(5, 128, buildings: false);
        Manifest manifest = FootAndDriveManifest(map);
        manifest.Control("foot_shooter").Actions.Add("use_item");
        manifest.KitCatalog.Add(new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit());
        // Item id > 255 previously collided in a byte field; must survive cleanly via CommandKind.UseItem + ushort Id.
        manifest.KitCatalog.Add(new ItemSheet { Id = 300, Class = "thrown", Fire = "single", Use = "throw", Effects = ["blast"], Count = 2, CooldownS = 2, UseS = 0.5f, FuseS = 3, ThrowMS = 18, BlastM = 8, BlastHalfM = 3 }.ToKit());
        manifest.KitCatalog.Add(KitEntrySpec.ForLeader(id: 50_300, effect: EffectKinds.Reveal, target: "entity", targets: ["person"], rank: Ranks.SquadLeader, cooldownS: 10, radiusM: 30));
        manifest.Vehicles.Add(new VehicleSpec
        {
            Id = 0,
            Class = "wheeled",
            ReachM = 3,
            Drive = new DriveSpec(),
            Seats = [new SeatSpec { Role = "driver", Mode = "drive", Shielded = true }],
        });

        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true });
        AddBot(world, 0, 0);
        world.OnChoice(new ChoiceMessage
        {
            Slot = 0,
            Kind = "loadout",
            Options = [new ChoiceOption { Items = [1, 300] }],
        });

        // Verify CommandKind.Seat emission when asking for a vehicle seat and Ability emission via Events + Commands.
        EventBatch events = new() { Tick = 1 };
        events.Add(new EventRecord { Kind = EventKind.Unit, A = 1, B = 0, C = (uint)Ranks.SquadLeader, Value = 0 });
        world.OnEvents(events);

        ObserveFrame observe = new() { Tick = 1, TimeMs = 33, EntityCount = 3, AgentCount = 1 };
        observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 40, Y = 64, Z = map.GroundAt(new Vector2(40, 64)), Health = 100 };
        observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 48, Y = 64, Z = map.GroundAt(new Vector2(48, 64)), Yaw = MathF.PI, Health = 100 };
        observe.Entities[2] = new EntityRecord { Id = 10, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, Appearance = 0, X = 41, Y = 64, Z = map.GroundAt(new Vector2(41, 64)), Health = 200 };
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
        ActFrame act = new();
        for (int t = 1; t <= 120; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 33);
            act.Count = 0;
            act.CommandCount = 0;
            world.Tick(observe, act);
            for (int i = 0; i < act.CommandCount; i++)
            {
                ref CommandRecord cmd = ref act.Commands[i];
                if (cmd.Kind == CommandKind.Seat)
                    Assert.Equal((ushort)0, cmd.Id);
                else if (cmd.Kind == CommandKind.Ability)
                    Assert.Equal((ushort)50_300, cmd.Id);
                else if (cmd.Kind == CommandKind.UseItem)
                    Assert.Equal((ushort)300, cmd.Id);
                else
                    Assert.Fail($"Unexpected CommandKind {cmd.Kind}");
            }
        }
        world.Close();
    }

    private static Agent AddBot(World world, int slot, int team)
    {
        world.AddAgent(slot, team);
        return world.Agents.First(a => a.Slot == slot);
    }
}
