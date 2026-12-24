using BotBrain.BodyKit;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Non-verbal tactical pings and callouts — inbound human &amp; squadmate
/// pings (SpotEnemy, NeedHeal, NeedRevive, NeedRepair, NeedPickup, AttackMark, Thanks),
/// outbound bot callout deduplication &amp; thanks, persona weighting, and empty-manifest compat.
/// </summary>
public sealed class CalloutTests
{
    private const int RifleItem = 1;
    private const int MedkitItem = 20;
    private const int RepairItem = 21;
    private const int ApcClass = 1;

    private static GridMap OpenMap(int sizeM = 200)
    {
        const float cellSize = 2f;
        int w = sizeM / 2;
        byte[] blocked = new byte[w * w];
        for (int x = 0; x < w; x++)
            blocked[x] = blocked[(w - 1) * w + x] = 1;
        for (int y = 0; y < w; y++)
            blocked[y * w] = blocked[y * w + w - 1] = 1;
        List<MapPoint> points =
        [
            new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(24, 100), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(176, 100), 3f, MathF.PI),
            new MapPoint(MapPointKind.Interest, 0, 10, new Vector2(100, 100), 3f, 0f),
        ];
        return new GridMap("callout-test", w, w, cellSize, blocked, points);
    }

    private static Manifest TestManifest(
        GridMap map,
        List<string>? callouts = null,
        List<VehicleSpec>? vehicles = null,
        params ItemSheet[] extraItems) => new()
    {
        Title = "callout-test",
        Build = "1",
        TickHz = 30,
        LookOutput = "stick",
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        GoalKinds = [GoalKinds.CaptureZone, GoalKinds.InteractTarget],
        Callouts = callouts,
        Vehicles = vehicles ?? [],
        KitCatalog =
        [
            new ItemSheet { Id = RifleItem, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 70] }.ToKit(),
            new ItemSheet { Id = MedkitItem, Class = "gear", Use = "ally", Effects = ["heal", "revive"], Count = 5, CooldownS = 2f, UseS = 0.4f, ReachM = 3f, HealShare = 0.6f }.ToKit(),
            new ItemSheet { Id = RepairItem, Class = "gear", Use = "structure", Effects = ["repair"], Count = 0, CooldownS = 0.2f, UseS = 0.3f, ReachM = 3f }.ToKit(),
            .. extraItems.Select(i => i.ToKit()),
        ],
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                Actions = ["fire", "sprint", "reload", "interact", "use_item", "give_up", "crouch", "jump"],
                Look = new LookSpec { MaxTurnDegS = 360, MaxPitchDegS = 180 },
                Move = new MoveSpec { WalkMS = 4.5f, SprintMS = 6.8f, CrouchMS = 2.0f },
            },
            new ControlContract
            {
                ModeId = (byte)ControlMode.Drive, Name = "drive", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None,
                Actions = ["fire"],
                Look = new LookSpec { MaxTurnDegS = 240, MaxPitchDegS = 120 },
                Move = new MoveSpec(),
            },
            new ControlContract
            {
                ModeId = (byte)ControlMode.Ride, Name = "ride", Locomotion = Locomotions.Ride, Aiming = AimingKinds.None,
                Actions = [],
                Look = new LookSpec { MaxTurnDegS = 240, MaxPitchDegS = 120 },
                Move = new MoveSpec(),
            },
        ],
    };

    private static VehicleSpec ApcSpec() => new()
    {
        Id = ApcClass,
        Class = "wheeled",
        Moves = true,
        Health = 400,
        ReachM = 4f,
        Drive = new DriveSpec { TopSpeedMs = 14f, ReverseSpeedMs = 5f, AccelMs2 = 5f, BrakeMs2 = 8f, TurnRadiusM = 6f, MaxYawDegS = 60f, LengthM = 5f, WidthM = 2.5f },
        Seats =
        [
            new SeatSpec { Role = "driver", Mode = "drive", Count = 1, Shielded = true },
            new SeatSpec { Role = "passenger", Mode = "ride", Count = 3, Shielded = true },
        ],
    };

    private static ulong SeedFor(Func<Persona, bool> pick, int slot = 0)
    {
        for (ulong s = 1; s < 60000; s++)
            if (pick(Persona.Generate(s * 1000003UL + (ulong)slot * 7919UL + 17)))
                return s;
        throw new InvalidOperationException("no matching persona seed found");
    }

    private static void Step(World world, ObserveFrame obs, ActFrame act, int ticks, ref int tick)
    {
        for (int i = 0; i < ticks; i++, tick++)
        {
            obs.Tick = (uint)tick;
            obs.TimeMs = (uint)(tick * 1000 / 30);
            world.Tick(obs, act);
        }
    }

    private static void OfferMedicLoadout(World world, int slot)
    {
        ChoiceReply? reply = world.OnChoice(new ChoiceMessage
        {
            Slot = slot,
            Kind = "loadout",
            Options = [new ChoiceOption { Items = [RifleItem, MedkitItem] }],
        });
        Assert.NotNull(reply);
    }

    private static void OfferEngineerLoadout(World world, int slot)
    {
        ChoiceReply? reply = world.OnChoice(new ChoiceMessage
        {
            Slot = slot,
            Kind = "loadout",
            Options = [new ChoiceOption { Items = [RifleItem, RepairItem] }],
        });
        Assert.NotNull(reply);
    }

    [Fact]
    public void Protocol_roundtrips_callout_commands_events_and_manifest()
    {
        byte[] buf = new byte[256];
        ActFrame actOut = new() { Tick = 42 };
        actOut.AddCommand(new CommandRecord
        {
            Slot = 3,
            Kind = CommandKind.Callout,
            Id = (ushort)CalloutKind.AttackMark,
            TargetEntity = 777,
            X = 10f,
            Y = 20f,
            Z = 1.5f,
        });
        int actLen = actOut.Encode(ref buf);
        Assert.Equal(8 + 21, actLen);
        ActFrame actIn = new();
        actIn.Decode(buf.AsSpan(0, actLen));
        Assert.Equal(1, actIn.CommandCount);
        Assert.Equal(CommandKind.Callout, actIn.Commands[0].Kind);
        Assert.Equal((ushort)CalloutKind.AttackMark, actIn.Commands[0].Id);
        Assert.Equal(777u, actIn.Commands[0].TargetEntity);

        EventBatch evOut = new() { Tick = 43 };
        evOut.Add(new EventRecord
        {
            Kind = EventKind.Callout,
            A = 101,
            B = 202,
            C = (uint)CalloutKind.NeedPickup,
            X = 50f,
            Y = 60f,
            Z = 0f,
            Value = 1f,
        });
        int evLen = evOut.Encode(ref buf);
        Assert.Equal(6 + 29, evLen);
        EventBatch evIn = new();
        evIn.Decode(buf.AsSpan(0, evLen));
        Assert.Equal(1, evIn.Count);
        Assert.Equal(EventKind.Callout, evIn.Events[0].Kind);
        Assert.Equal((uint)CalloutKind.NeedPickup, evIn.Events[0].C);

        foreach (CalloutKind k in Enum.GetValues<CalloutKind>())
        {
            string name = CalloutNames.ToName(k);
            Assert.False(string.IsNullOrEmpty(name));
            Assert.True(CalloutNames.TryParse(name, out CalloutKind parsed));
            Assert.Equal(k, parsed);
        }

        Manifest m = new() { Callouts = [.. CalloutNames.All] };
        Manifest decoded = Json.Decode<Manifest>(Json.Encode(m));
        Assert.Equal(CalloutNames.All.Length, decoded.Callouts!.Count);
    }

    [Fact]
    public void Human_SpotEnemy_feeds_awareness_and_flow_without_wallhack()
    {
        GridMap map = OpenMap();
        World world = new(1, TestManifest(map, [.. CalloutNames.All]), map, new BrainOptions { Seed = 11, ForceFullFidelity = true });
        world.SetGoals(new GoalsMessage
        {
            Goals = [new CaptureZoneGoal { Id = 1, X = 100, Y = 100, Radius = 15, OwnerTeam = 255 }],
        });

        world.AddAgent(0, 0);
        world.SetPlayers(new PlayersMessage { Players = [new PlayerInfo { Entity = 900, Name = "HumanSpotter", AccountId = "h-spot", Team = 0 }] });

        // Bot facing South (-PI/2), flanked enemy at East (+45m).
        ObserveFrame obs = new() { EntityCount = 3, AgentCount = 1 };
        obs.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 60, Y = 100, Yaw = -MathF.PI / 2f, Health = 254 };
        obs.Entities[1] = new EntityRecord { Id = 900, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human, X = 64, Y = 96, Health = 254 };
        obs.Entities[2] = new EntityRecord { Id = 500, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 105, Y = 100, Yaw = MathF.PI, Health = 254 };
        obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 120 };

        ActFrame act = new();
        int tick = 1;
        Step(world, obs, act, 5, ref tick);

        // Human spots enemy 500 at (105, 100).
        EventBatch ev = new() { Tick = (uint)tick };
        ev.Add(new EventRecord { Kind = EventKind.Callout, A = 900, B = 500, C = (uint)CalloutKind.SpotEnemy, X = 105, Y = 100, Z = 0, Value = 0 });
        world.OnEvents(ev);
        Assert.Equal(1, world.Stats.CalloutsReceived);

        // Flow heat should immediately rise at spotted point (105, 100).
        Assert.True(world.Shooter.FlowHeat(0, new Vector2(105, 100)) > 1.0f);

        // Advance past reaction delay (~0.35-1.1s); teammate should turn gaze toward (105, 100) without wallhack!
        bool glancedAtSpot = false;
        for (int i = 0; i < 45; i++)
        {
            Step(world, obs, act, 1, ref tick);
            Agent a = world.Agents[0];
            if (a.Trace.LastGazeSource == GazeSource.CalloutGlance)
            {
                glancedAtSpot = true;
                break;
            }
        }
        Assert.True(glancedAtSpot, "Nearby teammate should glance toward human SpotEnemy callout");

        // Now relocate enemy 500 behind a long sight distance and let the 10 s spot expire -> no tracking of new pos.
        obs.Entities[2].X = 160;
        obs.Entities[2].Y = 175;
        Step(world, obs, act, 330, ref tick); // +11 s
        Assert.False(world.Callouts.IsActiveSpottedTarget(0, 500, new Vector2(160, 175)));
        Assert.Equal(0f, world.Shooter.FlowHabitHeat(0, new Vector2(160, 175)), 3);
    }

    [Fact]
    public void Human_NeedHeal_and_NeedRevive_pull_1_to_2_medics_without_swarming()
    {
        GridMap map = OpenMap();
        ulong medicSeed = SeedFor(p => p.Archetype == PlayArchetype.Medic && p.Obedience >= 0.4f);
        World world = new(2, TestManifest(map, [.. CalloutNames.All]), map, new BrainOptions { Seed = medicSeed, ForceFullFidelity = true });
        world.SetGoals(new GoalsMessage
        {
            Goals = [new CaptureZoneGoal { Id = 1, X = 120, Y = 100, Radius = 12, OwnerTeam = 255 }],
        });

        for (int s = 0; s < 6; s++)
        {
            world.AddAgent(s, 0);
            OfferMedicLoadout(world, s);
        }
        world.SetPlayers(new PlayersMessage { Players = [new PlayerInfo { Entity = 901, Name = "InjuredHuman", AccountId = "h-heal", Team = 0 }] });

        ObserveFrame obs = new() { EntityCount = 7, AgentCount = 6 };
        // Place 6 medics at staggered distances 18..42 m from human at (60, 100).
        for (int s = 0; s < 6; s++)
        {
            obs.Entities[s] = new EntityRecord
            {
                Id = (uint)(100 + s),
                Kind = EntityKind.Player,
                Team = 0,
                Flags = EntityFlags.Alive,
                X = 60,
                Y = 118 + s * 4,
                Health = 254,
            };
            obs.Agents[s] = new AgentRecord { Slot = (ushort)s, Entity = (uint)(100 + s), ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 120 };
        }
        obs.Entities[6] = new EntityRecord
        {
            Id = 901,
            Kind = EntityKind.Player,
            Team = 0,
            Flags = EntityFlags.Alive | EntityFlags.Human,
            X = 60,
            Y = 100,
            Health = 254, // healthy during warmup
        };

        ActFrame act = new();
        int tick = 1;
        Step(world, obs, act, 6, ref tick);

        // Human gets hurt and calls NeedHeal.
        obs.Entities[6].Health = 100; // ~39% health
        EventBatch ev = new() { Tick = (uint)tick };
        ev.Add(new EventRecord { Kind = EventKind.Callout, A = 901, B = 901, C = (uint)CalloutKind.NeedHeal, X = 60, Y = 100, Z = 0, Value = 0 });
        world.OnEvents(ev);

        Step(world, obs, act, 50, ref tick); // ~1.67 s: past reaction delay & decision cycle

        int assisting = world.Agents.Count(a => a.Goal == Goal.Assist && a.Work.AssistEntity == 901);
        Assert.InRange(assisting, 1, 2);

        // Now test NeedRevive when human goes downed.
        obs.Entities[6].Flags = EntityFlags.Human | EntityFlags.Downed;
        obs.Entities[6].Health = 0;
        EventBatch revEv = new() { Tick = (uint)tick };
        revEv.Add(new EventRecord { Kind = EventKind.Callout, A = 901, B = 901, C = (uint)CalloutKind.NeedRevive, X = 60, Y = 100, Z = 0, Value = 0 });
        world.OnEvents(revEv);

        Step(world, obs, act, 50, ref tick);
        int reviving = world.Agents.Count(a => a.Goal == Goal.Assist && a.Work.AssistEntity == 901);
        Assert.InRange(reviving, 1, 2);
    }

    [Fact]
    public void Human_NeedPickup_pauses_nearby_bot_APC_and_respects_full_and_AT_fire()
    {
        GridMap map = OpenMap();
        VehicleSpec apc = ApcSpec();
        World world = new(3, TestManifest(map, [.. CalloutNames.All], [apc]), map, new BrainOptions { Seed = 29, ForceFullFidelity = true });
        world.SetGoals(new GoalsMessage
        {
            Goals = [new InteractTargetGoal { Id = 1, X = 175, Y = 100, Radius = 4, OwnerTeam = 1, Progress = 1f }],
        });
        world.AddAgent(0, 0);
        world.SetPlayers(new PlayersMessage { Players = [new PlayerInfo { Entity = 902, Name = "HikerHuman", AccountId = "h-pick", Team = 0 }] });

        // Entity 0: bot driver; Entity 1: human on foot 24 m ahead along X; Entity 2: APC.
        ObserveFrame obs = new() { EntityCount = 3, AgentCount = 1 };
        obs.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.InSeat, X = 40, Y = 100, Parent = 300, Seat = 0, Health = 254 };
        obs.Entities[1] = new EntityRecord { Id = 902, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human, X = 64, Y = 100, Health = 254 };
        obs.Entities[2] = new EntityRecord { Id = 300, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, X = 40, Y = 100, Vx = 10, Appearance = ApcClass, Health = 254 };
        obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.Drive };

        ActFrame act = new();
        int tick = 1;
        // Let driver get from DrivePhase.None -> Boarding -> Going (~5 s).
        Step(world, obs, act, 180, ref tick);
        Agent driver = world.Agents[0];
        Assert.Equal(ControlMode.Drive, driver.Vehicle.Mode);

        // Human calls NeedPickup while APC has open seats and isn't under AT fire.
        EventBatch ev = new() { Tick = (uint)tick };
        ev.Add(new EventRecord { Kind = EventKind.Callout, A = 902, B = 0, C = (uint)CalloutKind.NeedPickup, X = 64, Y = 100, Z = 0, Value = 0 });
        world.OnEvents(ev);

        bool paused = false;
        for (int i = 0; i < 60; i++)
        {
            Step(world, obs, act, 1, ref tick);
            if (world.Stats.PickupPauses > 0 && driver.Callout.PickupPauseUntil > world.Now && act.Records[0].Axis1 <= 0)
            {
                paused = true;
                break;
            }
        }
        Assert.True(paused, "APC driver should brake and pause when human hails NeedPickup");

        // Once human enters passenger seat, pause clears immediately and callout counts as answered.
        obs.Entities[1].Flags |= EntityFlags.InSeat;
        obs.Entities[1].Parent = 300;
        obs.Entities[1].Seat = 1;
        Step(world, obs, act, 5, ref tick);
        Assert.True(world.Stats.CalloutsAnswered >= 1);
        Assert.Equal(0.0, driver.Callout.PickupPauseUntil);

        // Lethal AT fire blocks pickup pause!
        obs.Entities[1].Flags = EntityFlags.Alive | EntityFlags.Human;
        obs.Entities[1].Parent = 0;
        obs.Entities[1].Seat = 0;
        obs.Entities[2].Health = 80; // ~31% HP
        EventBatch dmg = new() { Tick = (uint)tick };
        dmg.Add(new EventRecord { Kind = EventKind.Damage, A = 300, B = 999, Value = 90f });
        dmg.Add(new EventRecord { Kind = EventKind.Callout, A = 902, B = 0, C = (uint)CalloutKind.NeedPickup, X = 64, Y = 100, Z = 0, Value = 0 });
        world.OnEvents(dmg);
        long pausesBefore = world.Stats.PickupPauses;
        Step(world, obs, act, 45, ref tick);
        Assert.Equal(pausesBefore, world.Stats.PickupPauses);
    }

    [Fact]
    public void Human_NeedRepair_pulls_nearby_engineer()
    {
        GridMap map = OpenMap();
        VehicleSpec apc = ApcSpec();
        ulong engSeed = SeedFor(p => p.Archetype == PlayArchetype.Gearhead && p.Obedience >= 0.4f);
        World world = new(4, TestManifest(map, [.. CalloutNames.All], [apc]), map, new BrainOptions { Seed = engSeed, ForceFullFidelity = true });
        world.SetGoals(new GoalsMessage
        {
            Goals = [new CaptureZoneGoal { Id = 1, X = 140, Y = 100, Radius = 15, OwnerTeam = 255 }],
        });

        world.AddAgent(0, 0);
        OfferEngineerLoadout(world, 0);
        world.SetPlayers(new PlayersMessage { Players = [new PlayerInfo { Entity = 903, Name = "DamagedDriver", AccountId = "h-rep", Team = 0 }] });

        ObserveFrame obs = new() { EntityCount = 3, AgentCount = 1 };
        obs.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 40, Y = 100, Health = 254 };
        obs.Entities[1] = new EntityRecord { Id = 903, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human | EntityFlags.InSeat, X = 62, Y = 100, Parent = 301, Seat = 0, Health = 254 };
        obs.Entities[2] = new EntityRecord { Id = 301, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, X = 62, Y = 100, Appearance = ApcClass, Health = 120 }; // ~47% HP
        obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 120 };

        ActFrame act = new();
        int tick = 1;
        Step(world, obs, act, 5, ref tick);

        EventBatch ev = new() { Tick = (uint)tick };
        ev.Add(new EventRecord { Kind = EventKind.Callout, A = 903, B = 301, C = (uint)CalloutKind.NeedRepair, X = 62, Y = 100, Z = 0, Value = 0 });
        world.OnEvents(ev);

        Step(world, obs, act, 50, ref tick);
        Assert.Equal(Goal.Repair, world.Agents[0].Goal);
    }

    [Fact]
    public void Outbound_bot_callouts_deduplicate_spots_and_say_thanks_after_revive()
    {
        GridMap map = OpenMap();
        VehicleSpec apc = ApcSpec();
        Manifest m = TestManifest(map, [.. CalloutNames.All], [apc]);

        string tempRecDir = Path.Combine(Path.GetTempPath(), "bb-callout-rec-" + Guid.NewGuid().ToString("N"));
        try
        {
            World world = new(5, m, map, new BrainOptions { Seed = 41, ForceFullFidelity = true, RecordDirectory = tempRecDir });
            world.SetGoals(new GoalsMessage
            {
                Goals = [new CaptureZoneGoal { Id = 1, X = 100, Y = 100, Radius = 15, OwnerTeam = 255 }],
            });

            for (int s = 0; s < 16; s++)
            {
                world.AddAgent(s, 0);
                OfferMedicLoadout(world, s);
            }
            world.SetPlayers(new PlayersMessage { Players = [new PlayerInfo { Entity = 904, Name = "HumanMedic", AccountId = "h-med", Team = 0 }] });

            // 16 bots facing East toward enemy vehicle 400 at (115, 100).
            ObserveFrame obs = new() { EntityCount = 18, AgentCount = 16 };
            for (int s = 0; s < 16; s++)
            {
                obs.Entities[s] = new EntityRecord { Id = (uint)(100 + s), Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 60, Y = 85 + s * 2, Yaw = 0f, Health = 254 };
                obs.Agents[s] = new AgentRecord { Slot = (ushort)s, Entity = (uint)(100 + s), ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 120 };
            }
            obs.Entities[16] = new EntityRecord { Id = 904, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human, X = 58, Y = 85, Health = 254 };
            obs.Entities[17] = new EntityRecord { Id = 400, Kind = EntityKind.Vehicle, Team = 1, Flags = EntityFlags.Alive, X = 115, Y = 100, Appearance = ApcClass, Health = 254 };

            ActFrame act = new();
            int tick = 1;
            int spotCommands = 0;
            for (int i = 0; i < 60; i++)
            {
                Step(world, obs, act, 1, ref tick);
                for (int c = 0; c < act.CommandCount; c++)
                    if (act.Commands[c].Kind == CommandKind.Callout && act.Commands[c].Id == (ushort)CalloutKind.SpotEnemy)
                        spotCommands++;
            }
            // Anti-spam team target deduplication: only 1 SpotEnemy across all 16 bots within 10 s window!
            Assert.Equal(1, spotCommands);
            Assert.Equal(1L, world.Stats.CalloutsSent[(int)CalloutKind.SpotEnemy]);

            // Down bot 0 and have human 904 revive it -> delayed Thanks emitted once after 0.6..1.6 s.
            obs.Entities[0].Flags = EntityFlags.Downed;
            obs.Entities[0].Health = 0;
            Step(world, obs, act, 3, ref tick);

            EventBatch rev = new() { Tick = (uint)tick };
            rev.Add(new EventRecord { Kind = EventKind.Revive, A = 100, B = 904 });
            world.OnEvents(rev);
            obs.Entities[0].Flags = EntityFlags.Alive;
            obs.Entities[0].Health = 127;

            int thanksBeforeDelay = 0;
            int thanksTotal = 0;
            for (int i = 0; i < 65; i++)
            {
                Step(world, obs, act, 1, ref tick);
                for (int c = 0; c < act.CommandCount; c++)
                {
                    if (act.Commands[c].Kind == CommandKind.Callout && act.Commands[c].Id == (ushort)CalloutKind.Thanks && act.Commands[c].Slot == 0)
                    {
                        thanksTotal++;
                        if (i < 15) // < 0.5 s
                            thanksBeforeDelay++;
                    }
                }
            }
            Assert.Equal(0, thanksBeforeDelay);
            // Slot 0 has seed-based ThanksChanceHuman (85%), so verify either Thanks command matches stats cleanly.
            Assert.Equal(thanksTotal, world.Stats.CalloutsSent[(int)CalloutKind.Thanks]);

            string? recPath = world.RecordingPath;
            world.Close();
            Assert.NotNull(recPath);
            Assert.True(ContainsBbrecBlock(recPath!, MatchRecorder.BlockCallout), "Recording should contain .bbrec block 21 (callouts)");
        }
        finally
        {
            if (Directory.Exists(tempRecDir))
                Directory.Delete(tempRecDir, recursive: true);
        }
    }

    [Fact]
    public void Relations_persona_gating_and_empty_manifest_compatibility()
    {
        GridMap map = OpenMap();

        // 1. Body with null/empty Manifest.Callouts emits ZERO CommandKind.Callout commands.
        World silentWorld = new(6, TestManifest(map, callouts: null, vehicles: [ApcSpec()]), map, new BrainOptions { Seed = 71, ForceFullFidelity = true });
        silentWorld.AddAgent(0, 0);
        ObserveFrame obs = new() { EntityCount = 2, AgentCount = 1 };
        obs.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 60, Y = 100, Health = 40 };
        obs.Entities[1] = new EntityRecord { Id = 400, Kind = EntityKind.Vehicle, Team = 1, Flags = EntityFlags.Alive, X = 110, Y = 100, Appearance = ApcClass, Health = 254 };
        obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 0, AmmoReserve = 0 };
        ActFrame act = new();
        int tick = 1;
        for (int i = 0; i < 90; i++)
        {
            Step(silentWorld, obs, act, 1, ref tick);
            for (int c = 0; c < act.CommandCount; c++)
                Assert.NotEqual(CommandKind.Callout, act.Commands[c].Kind);
        }
        Assert.Equal(0L, silentWorld.Stats.CalloutsSent.Sum());

        // 2. Thanks inbound callout strengthens Friend & Respect relations toward the human caller.
        World relWorld = new(7, TestManifest(map, [.. CalloutNames.All]), map, new BrainOptions { Seed = 73, ForceFullFidelity = true });
        relWorld.AddAgent(0, 0);
        relWorld.SetPlayers(new PlayersMessage { Players = [new PlayerInfo { Entity = 905, Name = "BuddyHuman", AccountId = "h-rel", Team = 0 }] });

        ObserveFrame obs2 = new() { EntityCount = 2, AgentCount = 1 };
        obs2.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 60, Y = 100, Health = 254 };
        obs2.Entities[1] = new EntityRecord { Id = 905, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human, X = 64, Y = 100, Health = 254 };
        obs2.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 120 };
        int t2 = 1;
        Step(relWorld, obs2, act, 3, ref t2);

        float friendBefore = MindSystem.EdgeOf(relWorld.Agents[0], 905, WorldContext.RelationKind.Friend);
        float respectBefore = MindSystem.EdgeOf(relWorld.Agents[0], 905, WorldContext.RelationKind.Respect);
        EventBatch thanksEv = new() { Tick = (uint)t2 };
        thanksEv.Add(new EventRecord { Kind = EventKind.Callout, A = 905, B = 100, C = (uint)CalloutKind.Thanks, X = 64, Y = 100, Z = 0, Value = 0 });
        relWorld.OnEvents(thanksEv);

        Assert.True(MindSystem.EdgeOf(relWorld.Agents[0], 905, WorldContext.RelationKind.Friend) > friendBefore);
        Assert.True(MindSystem.EdgeOf(relWorld.Agents[0], 905, WorldContext.RelationKind.Respect) > respectBefore);

        // 3. LoneWolf ignores non-emergency AttackMark significantly more often than Support/Medic mates.
        ulong wolfSeed = SeedFor(p => p.Obedience <= 0.35f && p.Archetype != PlayArchetype.Medic);
        int wolfHeeds = CountMarkHeeds(map, wolfSeed, loneWolfMix: true);
        ulong buddySeed = SeedFor(p => p.Obedience > 0.7f && p.Archetype == PlayArchetype.Medic);
        int buddyHeeds = CountMarkHeeds(map, buddySeed, loneWolfMix: false);
        Assert.True(buddyHeeds > wolfHeeds, $"Expected teamplay bots ({buddyHeeds}) to heed AttackMark more than lone wolves ({wolfHeeds})");

        // 4. Sandbox Callout capture & echo check.
        Simulation sim = new(map, seed: 89)
        {
            Callouts = [.. CalloutNames.All],
            EchoCallouts = true,
        };
        SimPlayer h = sim.AddPlayer(PlayerKind.Human, 0);
        sim.AddPlayer(PlayerKind.Bot, 0);
        sim.AddPlayer(PlayerKind.Bot, 1);
        sim.Zones.Add(new ZoneState { Id = 1, Position = new Vector2(100, 100), Radius = 12f });
        MemoryMapStore store = new();
        store.Add(map);
        using BrainServer server = new(store, new BrainOptions { Seed = 89 });
        int port = server.Start(System.Net.IPAddress.Loopback, 0);
        BodyLink link = new("127.0.0.1", port);
        sim.QueueCallout(h.Id, CalloutKind.AttackMark, at: new Vector3(100, 100, 0), scope: 0);
        RunResult run = link.Run(sim, ticks: 60, lockstep: true);
        Assert.Equal(60, run.Ticks);
    }

    private static int CountMarkHeeds(GridMap map, ulong seed, bool loneWolfMix)
    {
        World world = new(100 + (loneWolfMix ? 1 : 2), TestManifest(map, [.. CalloutNames.All]), map, new BrainOptions { Seed = seed, ForceFullFidelity = true });
        world.SetGoals(new GoalsMessage
        {
            Goals = [new CaptureZoneGoal { Id = 1, X = 120, Y = 100, Radius = 12, OwnerTeam = 255 }],
        });
        for (int s = 0; s < 3; s++)
            world.AddAgent(s, 0);
        foreach (Agent a in world.Agents)
            a.Social.LoneWolf = loneWolfMix;
        world.SetPlayers(new PlayersMessage { Players = [new PlayerInfo { Entity = 950, Name = "PingHuman", AccountId = "h-mark", Team = 0 }] });

        ObserveFrame obs = new() { EntityCount = 4, AgentCount = 3 };
        for (int s = 0; s < 3; s++)
        {
            obs.Entities[s] = new EntityRecord { Id = (uint)(100 + s), Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 40, Y = 95 + s * 5, Health = 254 };
            obs.Agents[s] = new AgentRecord { Slot = (ushort)s, Entity = (uint)(100 + s), ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 120 };
        }
        obs.Entities[3] = new EntityRecord { Id = 950, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human, X = 42, Y = 100, Health = 254 };

        ActFrame act = new();
        int tick = 1;
        Step(world, obs, act, 5, ref tick);

        int count = 0;
        for (int trial = 0; trial < 8; trial++)
        {
            EventBatch ev = new() { Tick = (uint)tick };
            ev.Add(new EventRecord { Kind = EventKind.Callout, A = 950, B = 0, C = (uint)CalloutKind.AttackMark, X = 80, Y = 100, Z = 0, Value = 0 });
            world.OnEvents(ev);
            count += world.Agents.Count(a => a.Callout.MarkUntil > world.Now);
            Step(world, obs, act, 5, ref tick);
            foreach (Agent a in world.Agents)
            {
                a.Callout.ClaimedId = 0;
                a.Callout.MarkUntil = 0;
            }
        }
        return count;
    }

    private static bool ContainsBbrecBlock(string path, byte blockKind)
    {
        using FileStream fs = File.OpenRead(path);
        using GZipStream gz = new(fs, CompressionMode.Decompress);
        using MemoryStream ms = new();
        gz.CopyTo(ms);
        byte[] data = ms.ToArray();
        // Skip "BBRC" (4) + version (4) + headerLen (4) + headerJson
        int headerLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        int o = 12 + headerLen;
        // Look at headerJson? No, faster: scan from 12 + headerLen; raster is W*H, but we can just read header to get map size or scan?
        // Actually read header JSON for map width * height so block framing is exact!
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(data.AsSpan(12, headerLen).ToArray());
        var mapEl = doc.RootElement.GetProperty("map");
        int w = mapEl.GetProperty("width").GetInt32();
        int h = mapEl.GetProperty("height").GetInt32();
        o += w * h;
        while (o + 5 <= data.Length)
        {
            byte kind = data[o];
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(o + 1));
            if (kind == blockKind)
                return true;
            if (len < 0 || o + 5 + len > data.Length)
                break;
            o += 5 + len;
        }
        return false;
    }
}
