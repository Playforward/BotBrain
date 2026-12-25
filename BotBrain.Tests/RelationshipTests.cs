using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class RelationshipTests
{
    private static GridMap OpenArena(int size = 64)
    {
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + (size - 1)] = 1;
        return new GridMap("wave4-open", size, size, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(12, size * 0.5f), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(size - 12, size * 0.5f), 2),
        ]);
    }

    private static ulong WorldSeedForSlot0(Func<Persona, bool> predicate, ulong start = 1)
    {
        for (ulong seed = start; seed < start + 50_000; seed++)
        {
            Persona p = Persona.Generate(seed * 1000003UL + 17UL);
            if (predicate(p))
                return seed;
        }
        throw new InvalidOperationException("No matching world seed found.");
    }

    [Fact]
    public void Nemesis_overrides_closer_enemy_in_2v1_target_selection()
    {
        ulong seed = WorldSeedForSlot0(p => p.Skill >= 0.6f && p.Cast != CastKind.Holder, start: 51);
        GridMap map = OpenArena();
        Simulation sim = new(map, seed);
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(16, 32), yaw: 0f);
        SimPlayer stranger = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(34, 33), yaw: MathF.PI); // 18.0 m away
        SimPlayer nemesis = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(37, 31), yaw: MathF.PI);  // 21.0 m away
        stranger.Health = 1000f;
        nemesis.Health = 1000f;

        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.AddAgent(bot.Slot, bot.Team);
        world.SetGoals(sim.BuildObjectives());

        Agent agent = world.Agents[0];
        agent.Social.EdgeCount = 1;
        agent.Social.Edges[0] = new MindSystem.RelationEdge
        {
            Entity = nemesis.Id,
            Anger = 0.90f,
            Touched = 0.1,
            Faded = 0.1,
        };

        ObserveFrame observe = new();
        ActFrame act = new();
        for (int t = 0; t < Simulation.TickHz * 4; t++)
        {
            sim.Step();
            stranger.Position = new Vector2(34, 33);
            nemesis.Position = new Vector2(37, 31);
            stranger.Held = 1;
            nemesis.Held = 1;
            sim.FillObserve(observe);
            observe.Entities[1].Flags |= EntityFlags.Firing;
            observe.Entities[2].Flags |= EntityFlags.Firing;
            world.Tick(observe, act);
            sim.ApplyAct(act);
            agent.Spawn.BeatUntil = 0;
            if (agent.Goal == Goal.Engage && agent.TargetEntity == nemesis.Id)
                break;
        }
        world.Close();

        Assert.Equal(Goal.Engage, agent.Goal);
        Assert.Equal(nemesis.Id, agent.TargetEntity);
        Assert.NotEqual(stranger.Id, agent.TargetEntity);
    }

    [Fact]
    public void Medic_prioritizes_friend_over_closer_stranger()
    {
        ulong seed = WorldSeedForSlot0(p => p.Archetype == PlayArchetype.Medic);
        GridMap map = OpenArena();
        Manifest manifest = new()
        {
            Title = "wave4-medic",
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            Controls =
            [
                new ControlContract
                {
                    ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                    Actions = ["fire", "sprint", "use_item"],
                    Look = new LookSpec(),
                },
            ],
            GoalKinds = [GoalKinds.InteractTarget],
            KitCatalog =
            [
                new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit(),
                new ItemSheet { Id = 2, Class = "gear", Use = "ally", Effects = ["revive"], ReachM = 3f, CooldownS = 5f, UseS = 0.5f }.ToKit(),
            ],
        };
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.AddAgent(0, 0);
        Agent medic = world.Agents[0];
        world.OnChoice(new ChoiceMessage
        {
            Slot = 0,
            Kind = "loadout",
            Options = [new ChoiceOption { Items = [1, 2] }],
        });
        world.SetGoals(new GoalsMessage());

        uint strangerId = 201, friendId = 202;
        medic.Social.EdgeCount = 1;
        medic.Social.Edges[0] = new MindSystem.RelationEdge { Entity = friendId, Friend = 0.85f, Touched = 0.1, Faded = 0.1 };

        float z = map.GroundAt(new Vector2(20, 32));
        ObserveFrame observe = new() { Tick = 1, TimeMs = 33, EntityCount = 3, AgentCount = 1 };
        observe.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 32, Z = z, Health = 200 };
        observe.Entities[1] = new EntityRecord { Id = strangerId, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Downed, X = 30, Y = 32, Z = z, Health = 0 }; // 10 m
        observe.Entities[2] = new EntityRecord { Id = friendId, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Downed, X = 33, Y = 32, Z = z, Health = 0 };   // 13 m
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };

        ActFrame act = new();
        for (int t = 1; t <= Simulation.TickHz; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 33);
            world.Tick(observe, act);
            if (medic.Goal == Goal.Assist)
                break;
        }
        world.Close();

        Assert.Equal(Goal.Assist, medic.Goal);
        Assert.Equal(friendId, medic.Work.AssistEntity);
    }

    [Fact]
    public void Savior_bonus_and_human_gesture_build_friend_and_respect()
    {
        ulong seed = WorldSeedForSlot0(p => p.Composure <= 0.4f);
        GridMap map = OpenArena();
        Simulation sim = new(map, seed) { ExtendedVerbs = true };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0f);
        SimPlayer humanAlly = sim.AddPlayer(PlayerKind.Human, 0, new Vector2(23, 32), yaw: MathF.PI); // facing bot at 3 m
        SimPlayer attacker = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(36, 32), yaw: MathF.PI);
        attacker.Alive = false; // no enemy in sight during Step 1 out-of-combat gesture

        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.AddAgent(bot.Slot, bot.Team);
        world.SetGoals(sim.BuildObjectives());

        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();

        // Step 1: human crouch-spams near friendly bot -> gesture bonding adds Friend.
        for (int t = 0; t < 3 * Simulation.TickHz; t++)
        {
            sim.Step();
            attacker.Alive = false; // the simulation would bring it back
            humanAlly.Position = bot.Position + new Vector2(3.0f, 0);
            humanAlly.Yaw = MathF.PI;
            humanAlly.Crouched = t is >= 35 and <= 41 or >= 48 and <= 54 or >= 61 and <= 67;
            sim.FillObserve(observe);
            world.Tick(observe, act);
        }
        Agent a = world.Agents[0];
        float friendAfterGesture = MindSystem.EdgeOf(a, humanAlly.Id, WorldContext.RelationKind.Friend);
        Assert.True(friendAfterGesture >= 0.10f, $"expected human gesture to build Friend >= 0.10, got {friendAfterGesture:F3}");

        // Step 2: attacker shoots bot to low HP, then human kills attacker within 2.5 s -> Savior bonus.
        sim.Step(); // Step clears Events; add Events AFTER Step()!
        attacker.Alive = true;
        bot.Health = 40f;
        sim.Events.Add(new EventRecord { Kind = EventKind.Damage, A = bot.Id, B = attacker.Id, X = -1, Y = 0, Z = 0 });
        sim.FillObserve(observe);
        sim.FillEvents(events);
        world.OnEvents(events);
        world.Tick(observe, act);

        sim.Step();
        attacker.Alive = false;
        sim.Events.Add(new EventRecord { Kind = EventKind.Death, A = attacker.Id, B = humanAlly.Id });
        sim.FillObserve(observe);
        sim.FillEvents(events);
        world.OnEvents(events);
        world.Tick(observe, act);
        world.Close();

        float friendAfterSavior = MindSystem.EdgeOf(a, humanAlly.Id, WorldContext.RelationKind.Friend);
        float respectAfterSavior = MindSystem.EdgeOf(a, humanAlly.Id, WorldContext.RelationKind.Respect);
        Assert.True(friendAfterSavior > friendAfterGesture + 0.15f,
            $"expected savior kill to add Friend (was {friendAfterGesture:F3}, now {friendAfterSavior:F3})");
        Assert.True(respectAfterSavior >= 0.10f, $"expected savior kill to add Respect >= 0.10, got {respectAfterSavior:F3}");
    }

    [Fact]
    public void Nemesis_payback_breaks_tilt_and_sets_confident()
    {
        ulong seed = WorldSeedForSlot0(p => p.Composure > 0.2f);
        GridMap map = OpenArena();
        Simulation sim = new(map, seed);
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0f);
        SimPlayer nemesis = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(28, 32), yaw: MathF.PI);

        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.AddAgent(bot.Slot, bot.Team);
        world.SetGoals(sim.BuildObjectives());

        Agent a = world.Agents[0];
        a.Social.Mood = Mood.Sulky;
        a.Social.MoodUntil = 120;
        a.Social.SulkyKillsToBreak = 2;
        a.Social.EdgeCount = 1;
        a.Social.Edges[0] = new MindSystem.RelationEdge { Entity = nemesis.Id, Anger = 0.85f, Touched = 0.1, Faded = 0.1 };

        ObserveFrame observe = new();
        EventBatch events = new();
        sim.Step();
        sim.FillObserve(observe);
        world.Tick(observe, new ActFrame());

        sim.Step();
        nemesis.Alive = false;
        sim.Events.Add(new EventRecord { Kind = EventKind.Death, A = nemesis.Id, B = bot.Id });
        sim.FillObserve(observe);
        sim.FillEvents(events);
        world.OnEvents(events);
        world.Tick(observe, new ActFrame());
        world.Close();

        Assert.Equal(Mood.Confident, a.Social.Mood);
        Assert.True(MindSystem.EdgeOf(a, nemesis.Id, WorldContext.RelationKind.Anger) < 0.65f,
            $"expected payback kill to settle anger, got {MindSystem.EdgeOf(a, nemesis.Id, WorldContext.RelationKind.Anger):F3}");
    }

    [Fact]
    public void Counter_loadout_adapts_to_long_range_and_vehicle_nemesis()
    {
        ulong seed = WorldSeedForSlot0(p => p.Skill >= 0.4f && p.Archetype is PlayArchetype.Wildcard or PlayArchetype.Duelist, start: 101);
        GridMap map = OpenArena(128);
        Manifest manifest = new()
        {
            Title = "wave4-counter",
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            Controls =
            [
                new ControlContract
                {
                    ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                    Actions = ["fire", "sprint", "use_item"],
                    Look = new LookSpec(),
                },
                new ControlContract { ModeId = (byte)ControlMode.Drive, Name = "drive", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None },
            ],
            GoalKinds = [GoalKinds.InteractTarget],
            KitCatalog =
            [
                new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 55] }.ToKit(),
                new ItemSheet { Id = 2, Class = "sniper", Fire = "single", Mag = 8, ReloadS = 2.6f, RoundsPerS = 1.5f, RangeM = [15, 110] }.ToKit(),
                new ItemSheet { Id = 3, Class = "gear", Use = "throw", Effects = ["smoke"], ThrowMS = 16, FuseS = 1.5f, AreaM = 5f, Count = 2, CooldownS = 5f }.ToKit(),
                new ItemSheet { Id = 4, Class = "launcher", Fire = "single", Use = "aim_fire", Effects = ["blast"], Mag = 2, ReloadS = 3f, RoundsPerS = 0.5f, RangeM = [5, 90] }.ToKit(),
            ],
            Vehicles =
            [
                new VehicleSpec
                {
                    Id = 0,
                    Class = "wheeled",
                    ReachM = 3,
                    Drive = new DriveSpec(),
                    Seats = [new SeatSpec { Role = "driver", Mode = "drive", Shielded = true }],
                },
            ],
        };

        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.AddAgent(0, 0);
        Agent bot = world.Agents[0];
        world.SetGoals(new GoalsMessage());

        float z = map.GroundAt(new Vector2(20, 64));
        ObserveFrame observe = new() { Tick = 1, TimeMs = 33, EntityCount = 4, AgentCount = 1 };
        observe.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 64, Z = z, Health = 200 };
        observe.Entities[1] = new EntityRecord { Id = 200, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 95, Y = 64, Z = z, Health = 200 }; // 75 m sniper
        observe.Entities[2] = new EntityRecord { Id = 300, Kind = EntityKind.Vehicle, Team = 1, Flags = EntityFlags.Alive, Appearance = 0, X = 40, Y = 64, Z = z, Health = 200 };
        observe.Entities[3] = new EntityRecord { Id = 201, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | EntityFlags.InSeat, Parent = 300, Seat = 0, X = 40, Y = 64, Z = z, Health = 200 };
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };

        // Die twice to 75 m sniper nemesis -> NemesisLongRangeKills == 2.
        for (int k = 0; k < 2; k++)
        {
            observe.Tick++;
            observe.TimeMs += 33;
            observe.Entities[0].Flags = EntityFlags.Alive;
            world.Tick(observe, new ActFrame());

            EventBatch dmg = new() { Tick = observe.Tick };
            dmg.Add(new EventRecord { Kind = EventKind.Damage, A = 100, B = 200, X = -1, Y = 0, Z = 0 });
            world.OnEvents(dmg);

            observe.Tick++;
            observe.TimeMs += 33;
            observe.Entities[0].Flags = 0;
            world.Tick(observe, new ActFrame());
        }
        Assert.Equal(2, bot.Social.NemesisLongRangeKills);

        int sniperCount = 0;
        for (int i = 0; i < 40; i++)
        {
            ChoiceReply? rep = world.OnChoice(new ChoiceMessage
            {
                Slot = 0,
                Kind = "loadout",
                Options = [new ChoiceOption { Items = [1] }, new ChoiceOption { Items = [2, 3] }],
            });
            if (rep?.Option == 1)
                sniperCount++;
        }
        Assert.True(sniperCount >= 22, $"expected counter-loadout to favor sniper+smoke against long-range nemesis, got {sniperCount}/40");

        // Now die twice to vehicle driver nemesis -> NemesisVehicleKills == 2 -> picks launcher option more often.
        for (int k = 0; k < 2; k++)
        {
            observe.Tick++;
            observe.TimeMs += 33;
            observe.Entities[0].Flags = EntityFlags.Alive;
            world.Tick(observe, new ActFrame());

            EventBatch dmg = new() { Tick = observe.Tick };
            dmg.Add(new EventRecord { Kind = EventKind.Damage, A = 100, B = 201, X = -1, Y = 0, Z = 0 });
            world.OnEvents(dmg);

            observe.Tick++;
            observe.TimeMs += 33;
            observe.Entities[0].Flags = 0;
            world.Tick(observe, new ActFrame());
        }
        Assert.Equal(2, bot.Social.NemesisVehicleKills);

        int avCount = 0;
        for (int i = 0; i < 40; i++)
        {
            ChoiceReply? rep = world.OnChoice(new ChoiceMessage
            {
                Slot = 0,
                Kind = "loadout",
                Options = [new ChoiceOption { Items = [1] }, new ChoiceOption { Items = [1, 4] }],
            });
            if (rep?.Option == 1)
                avCount++;
        }
        world.Close();
        Assert.True(avCount >= 24, $"expected counter-loadout to favor anti-vehicle kit against vehicle nemesis, got {avCount}/40");
    }

    [Fact]
    public void Party_and_buddy_cohesion_beats_solo_control()
    {
        GridMap map = MapGenerator.Generate(14, 160, buildings: true);
        (List<float> partyDists, int sameSiteTicks, int totalSiteTicks) Run(bool keepParties)
        {
            List<float> dists = [];
            int sameSite = 0, totalSite = 0;
            // Thirty matches (twelve were still too few, 2026-12-23): in some, the two without a party happen to walk side by side all the way (7.8 m in the
            // median), so three were seed luck whatever the brain did (2026-12-22).
            for (ulong seed = 101; seed <= 130; seed++)
            {
                Simulation sim = new(map, seed);
                for (int i = 0; i < 8; i++)
                    sim.AddPlayer(PlayerKind.Bot, i < 4 ? (byte)0 : (byte)1, new Vector2(i < 4 ? 20 : 140, 60 + (i % 4) * 8), 0);

                // The party is forced after seating, so the individuality layers' party sharing
                // (a party's shared night, MindSystem.Session.cs) cannot apply: they are off here.
                World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = Fixtures.WithoutIndividuality() });
                foreach (SeatInfo s in sim.BuildSeats().Slots)
                    world.AddAgent(s.Slot, s.Team);

                // Force slots 0 and 1 into the same party (or dissolve in control).
                if (keepParties)
                {
                    world.Agents[0].Social.Party = 0;
                    world.Agents[1].Social.Party = 0;
                    world.Agents[0].Social.LoneWolf = false;
                    world.Agents[1].Social.LoneWolf = false;
                    world.Agents[0].Social.Edges[0] = new MindSystem.RelationEdge { Entity = sim.Players[1].Id, Friend = 0.85f, Touched = 0.1, Faded = 0.1 };
                    world.Agents[1].Social.Edges[0] = new MindSystem.RelationEdge { Entity = sim.Players[0].Id, Friend = 0.85f, Touched = 0.1, Faded = 0.1 };
                    world.Agents[0].Social.EdgeCount = 1;
                    world.Agents[1].Social.EdgeCount = 1;
                }
                else
                {
                    foreach (Agent ag in world.Agents)
                        ag.Social.Party = -1;
                }

                // Multi-objective interact layout to test same-site bias.
                world.SetGoals(new GoalsMessage
                {
                    Goals =
                    [
                        new InteractTargetGoal { Id = 0, X = 80, Y = 45, Z = map.GroundAt(new Vector2(80, 45)), Radius = 4, OwnerTeam = 1 },
                        new InteractTargetGoal { Id = 1, X = 80, Y = 115, Z = map.GroundAt(new Vector2(80, 115)), Radius = 4, OwnerTeam = 1 },
                    ],
                });

                ObserveFrame observe = new();
                ActFrame act = new();
                EventBatch events = new();
                for (int t = 0; t < 45 * Simulation.TickHz; t++)
                {
                    sim.Step();
                    sim.FillObserve(observe);
                    sim.FillEvents(events);
                    world.OnEvents(events);
                    world.Tick(observe, act);
                    sim.ApplyAct(act);

                    if (t % 10 == 0 && sim.Players[0].Alive && sim.Players[1].Alive)
                    {
                        dists.Add(Vector2.Distance(sim.Players[0].Position, sim.Players[1].Position));
                        if (world.Agents[0].Objectives.Site >= 0 && world.Agents[1].Objectives.Site >= 0)
                        {
                            totalSite++;
                            if (world.Agents[0].Objectives.Site == world.Agents[1].Objectives.Site)
                                sameSite++;
                        }
                    }
                }
                world.Close();
            }
            dists.Sort();
            return (dists, sameSite, totalSite);
        }

        var (partyDists, partySame, partyTotal) = Run(keepParties: true);
        var (soloDists, _, _) = Run(keepParties: false);
        float partyP50 = partyDists[partyDists.Count / 2];
        float soloP50 = soloDists[soloDists.Count / 2];

        Assert.True(partyP50 <= soloP50 * 0.60f,
            $"expected party median distance ({partyP50:F1} m) <= 60% of solo control ({soloP50:F1} m)");
        Assert.True(partyTotal > 0 && partySame >= partyTotal * 0.6f,
            $"expected party mates to bias onto the same objective site ({partySame}/{partyTotal})");
    }

    [Fact]
    public void Driver_extends_boarding_wait_for_approaching_buddy_and_crew_bonds()
    {
        GridMap map = OpenArena(160);
        Manifest manifest = new()
        {
            Title = "wave4-drive",
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            Controls =
            [
                new ControlContract
                {
                    ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                    Actions = ["fire", "sprint"],
                    Look = new LookSpec(),
                },
                new ControlContract
                {
                    ModeId = (byte)ControlMode.Turret, Name = "turret", Locomotion = Locomotions.Turret,
                    Actions = ["fire"],
                    Look = new LookSpec { MaxTurnDegS = 160f, MaxPitchDegS = 120f },
                },
                new ControlContract { ModeId = (byte)ControlMode.Drive, Name = "drive", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None },
            ],
            GoalKinds = [GoalKinds.InteractTarget],
            KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit()],
            Vehicles =
            [
                new VehicleSpec
                {
                    Id = 0,
                    Class = "apc",
                    Moves = true,
                    ReachM = 3.5f,
                    Drive = new DriveSpec { TopSpeedMs = 12f, MaxYawDegS = 60f },
                    Seats =
                    [
                        new SeatSpec { Role = "driver", Mode = "drive", Shielded = true },
                        new SeatSpec { Role = "passenger", Mode = "ride", Shielded = true },
                    ],
                },
            ],
        };

        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 99 });
        world.AddAgent(0, 0);
        world.AddAgent(1, 0);
        Agent driver = world.Agents[0];
        Agent buddy = world.Agents[1];
        driver.Social.Party = 5;
        buddy.Social.Party = 5;
        world.SetGoals(new GoalsMessage
        {
            Goals = [new InteractTargetGoal { Id = 0, X = 145, Y = 80, Z = map.GroundAt(new Vector2(145, 80)), Radius = 4, OwnerTeam = 1 }],
        });

        float z = map.GroundAt(new Vector2(20, 80));
        ObserveFrame observe = new() { Tick = 1, TimeMs = 33, EntityCount = 3, AgentCount = 2 };
        observe.Entities[0] = new EntityRecord { Id = 10, Kind = EntityKind.Vehicle, Team = 0, Flags = EntityFlags.Alive, Appearance = 0, X = 20, Y = 80, Z = z, Health = 200 };
        observe.Entities[1] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.InSeat, Parent = 10, Seat = 0, X = 20, Y = 80, Z = z, Health = 200 };
        // Buddy running toward the vehicle within 16 m.
        observe.Entities[2] = new EntityRecord { Id = 101, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, Parent = 0, X = 36, Y = 80, Z = z, Vx = -4.5f, Vy = 0f, Health = 200 };
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.Drive, AmmoInMag = 30 };
        observe.Agents[1] = new AgentRecord { Slot = 1, Entity = 101, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };

        ActFrame act = new();
        bool sawExtension = false, boarded = false, backdated = false;
        for (int t = 1; t <= 22 * Simulation.TickHz; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 33);
            world.Tick(observe, act);
            while (driver.Vehicle.DriveJob is { IsCompleted: false })
                Thread.Sleep(2);
            if (driver.Vehicle.DriveBuddyWaitExtended && driver.Vehicle.DrivePhase == DrivePhase.Boarding)
                sawExtension = true;
            if (boarded && !backdated)
            {
                backdated = true;
                buddy.Vehicle.SeatedAt = 0.1; // > 0, so once _now >= 10.1 s crew bond (>= 10 s seated) fires
                buddy.Social.LastCrewBondAt = double.NegativeInfinity;
            }
            if ((sawExtension || t >= 11 * Simulation.TickHz) && !boarded)
            {
                boarded = true;
                observe.Entities[2].Flags = EntityFlags.Alive | EntityFlags.InSeat;
                observe.Entities[2].Parent = 10;
                observe.Entities[2].Seat = 1;
                observe.Entities[2].Vx = 0;
                observe.Agents[1].ControlMode = ControlMode.Ride;
                buddy.Social.Party = -1;
                buddy.Social.EdgeCount = 0;
            }
        }
        world.Close();

        Assert.True(sawExtension, "expected driver to extend boarding window when buddy ran toward vehicle");
        float crewFriend = MindSystem.EdgeOf(buddy, 100, WorldContext.RelationKind.Friend);
        Assert.True(crewFriend >= 0.10f, $"expected crew bond after >=10s riding together, got {crewFriend:F3}");
    }
}
