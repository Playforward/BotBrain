using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class ArchetypeSignatureTests
{
    private static GridMap OpenArena()
    {
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        return new GridMap("wave2-open", 64, 64, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(16, 32), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(48, 32), 2),
            new(MapPointKind.Zone, 255, 0, new Vector2(56, 32), 4),
        ]);
    }

    private static ulong WorldSeedForSlot0(Func<Persona, bool> predicate, ulong start = 1)
    {
        for (ulong seed = start; seed < start + 40_000; seed++)
        {
            Persona p = Persona.Generate(seed * 1000003UL + 17UL);
            if (predicate(p))
                return seed;
        }
        throw new InvalidOperationException("No matching world seed found.");
    }

    private static World RunInProcess(Simulation sim, int ticks, ulong seed = 1, Action<Simulation, World>? onTick = null)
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
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            onTick?.Invoke(sim, world);
        }
        world.Close();
        return world;
    }

    [Fact]
    public void Archetype_population_has_sharp_corners_and_tuning_shares_override()
    {
        List<Persona> ps = [.. Enumerable.Range(1, 4000).Select(i => Persona.Generate((ulong)i * 7919UL + 17))];
        Dictionary<PlayArchetype, Persona[]> byArch = ps.GroupBy(p => p.Archetype).ToDictionary(g => g.Key, g => g.ToArray());

        Assert.Equal(10, byArch.Count);
        Assert.All(ps, p => Assert.InRange(p.Signatures.Length, 1, 2));

        Assert.True(byArch[PlayArchetype.Camper].Average(p => p.PreferredRange)
            >= byArch[PlayArchetype.Rusher].Average(p => p.PreferredRange) + 18f);
        Assert.True(byArch[PlayArchetype.Duelist].Average(p => p.Skill)
            >= byArch[PlayArchetype.Casual].Average(p => p.Skill) + 1.8f);
        Assert.True(byArch[PlayArchetype.Medic].Average(p => GearHabits.Of(p, p.Savvy).Medic)
            >= byArch[PlayArchetype.Rusher].Average(p => GearHabits.Of(p, p.Savvy).Medic) + 0.35f);
        Assert.True(byArch[PlayArchetype.Gearhead].Average(p => p.DriveLove)
            >= byArch[PlayArchetype.Rusher].Average(p => p.DriveLove) + 0.25f);
        Assert.True(byArch[PlayArchetype.Flanker].Average(p => p.Flank)
            >= byArch[PlayArchetype.Breacher].Average(p => p.Flank) + 0.35f);

        TuningProfile custom = TuningProfile.LoadFromJson("""
        {
          "archetypes": {
            "shares": {
              "rusher": 0.5,
              "camper": 0.5
            }
          }
        }
        """);
        World world = new(1, new Manifest
        {
            Title = "custom-arch",
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact"] }],
        }, OpenArena(), new BrainOptions { Seed = 9, Tuning = custom });

        for (int s = 0; s < 64; s++)
            world.AddAgent(s, s % 2);

        Assert.All(world.Agents, a => Assert.True(a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Camper));
        Assert.Contains(world.Agents, a => a.P.Archetype == PlayArchetype.Rusher);
        Assert.Contains(world.Agents, a => a.P.Archetype == PlayArchetype.Camper);
        world.Close();
    }

    [Fact]
    public void Causal_rookie_traits_lower_eyeline_and_sensitivity_compared_to_skilled()
    {
        List<Persona> ps = [.. Enumerable.Range(1, 2000).Select(i => Persona.Generate((ulong)i * 7919UL + 17))];
        Persona[] casuals = [.. ps.Where(p => p.Archetype == PlayArchetype.Casual)];
        Persona[] duelists = [.. ps.Where(p => p.Archetype == PlayArchetype.Duelist)];

        Assert.True(casuals.Average(p => p.EyeLine) < duelists.Average(p => p.EyeLine) - 0.02f);
        Assert.True(casuals.Average(p => p.Sensitivity) < duelists.Average(p => p.Sensitivity) - 0.12f);
        Assert.Contains(casuals, p => p.TrackSlots == 2);
    }

    [Fact]
    public void Signature_spawn_hopper_hops_out_of_spawn()
    {
        ulong seed = WorldSeedForSlot0(p => p.HasSignature("spawn_hopper") && p.Cast != CastKind.Holder);
        Simulation sim = new(OpenArena(), seed) { ExtendedVerbs = true };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 32), yaw: 0);

        RunInProcess(sim, 6 * Simulation.TickHz, seed);

        Assert.True(bot.Jumps >= 2, $"expected spawn_hopper to perform >=2 spawn hops, saw {bot.Jumps}");
    }

    [Fact]
    public void Signature_drop_shotter_uses_posture_in_close_open_duels()
    {
        ulong seed = WorldSeedForSlot0(p => p.HasSignature("drop_shotter") && p.Camper < 0.2f);
        Simulation sim = new(OpenArena(), seed) { ExtendedVerbs = true };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0);
        SimPlayer dummy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(31, 32), yaw: MathF.PI);

        RunInProcess(sim, 6 * Simulation.TickHz, seed, onTick: (_, _) => dummy.Health = 100f);

        Assert.True(bot.ProneTicks + bot.CrouchTicks > 5,
            $"expected drop_shotter to drop prone/crouch in open 11 m duel, saw Prone={bot.ProneTicks}, Crouch={bot.CrouchTicks}");
    }

    [Fact]
    public void Signature_corner_suppressor_continues_firing_briefly_when_target_ducks_behind_cover()
    {
        List<MapPoint> points =
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(10, 20), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(35, 20), 2),
            new(MapPointKind.Zone, 255, 0, new Vector2(40, 24), 4),
        ];
        // Wall in middle y=10..21 at x=25: dummy starts above wall (y=24) in view, then steps behind it (y=15).
        byte[] blocked = new byte[48 * 48];
        for (int i = 0; i < 48; i++)
            blocked[i] = blocked[47 * 48 + i] = blocked[i * 48] = blocked[i * 48 + 47] = 1;
        for (int y = 10; y <= 21; y++)
            blocked[y * 48 + 25] = 1;
        GridMap map = new("suppress-wall", 48, 48, 1f, blocked, points);

        ulong seed = WorldSeedForSlot0(p => p.HasSignature("corner_suppressor") && p.Skill >= 0f);
        Simulation sim = new(map, seed) { ExtendedVerbs = true };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(16, 24), yaw: 0);
        SimPlayer dummy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(30, 24), yaw: MathF.PI);

        int shotsAtDuck = 0, shotsAfterDuck = 0, duckTick = -1;
        RunInProcess(sim, 6 * Simulation.TickHz, seed, onTick: (s, _) =>
        {
            dummy.Health = 100f;
            if (duckTick < 0 && bot.Shots >= 2)
            {
                duckTick = (int)s.Tick;
                dummy.Position = new Vector2(30, 15);
                shotsAtDuck = bot.Shots;
            }
            if (duckTick >= 0 && s.Tick == (uint)(duckTick + (int)(1.5f * Simulation.TickHz)))
                shotsAfterDuck = bot.Shots;
        });

        Assert.True(shotsAtDuck > 0, "expected corner_suppressor to engage while target visible");
        Assert.True(shotsAfterDuck > shotsAtDuck,
            $"expected corner_suppressor to fire suppressing rounds after occlusion (atDuck={shotsAtDuck}, after={shotsAfterDuck})");
    }

    [Fact]
    public void Clean_1v1_duels_separate_high_and_low_skill_by_at_least_70_percent()
    {
        GridMap map = OpenArena();
        int highWins = 0, lowWins = 0;
        ulong startHigh = 1, startLow = 10000;

        for (int duel = 0; duel < 30; duel++)
        {
            ulong highWorldSeed = WorldSeedForSlot0(p => p.Skill >= 1.3f, startHigh);
            startHigh = highWorldSeed + 1;
            ulong lowWorldSeed = WorldSeedForSlot0(p => p.Skill <= -1.0f, startLow);
            startLow = lowWorldSeed + 1;

            Persona highP = Persona.Generate(highWorldSeed * 1000003UL + 17UL);
            Persona lowP = Persona.Generate(lowWorldSeed * 1000003UL + 17UL);
            Assert.True(highP.Skill - lowP.Skill > 2.0f);

            Simulation sim = new(map, (ulong)(duel + 1)) { ExtendedVerbs = true };
            bool swapSides = (duel & 1) == 1;
            SimPlayer highBot = sim.AddPlayer(PlayerKind.Bot, 0,
                swapSides ? new Vector2(44, 32) : new Vector2(20, 32),
                yaw: swapSides ? MathF.PI : 0f);
            SimPlayer lowBot = sim.AddPlayer(PlayerKind.Bot, 1,
                swapSides ? new Vector2(20, 32) : new Vector2(44, 32),
                yaw: swapSides ? 0f : MathF.PI);

            Manifest m = sim.BuildManifest();
            World highWorld = new(1, m, map, new BrainOptions { ForceFullFidelity = true, Seed = highWorldSeed });
            highWorld.AddAgent(highBot.Slot, 0);
            highWorld.SetGoals(sim.BuildObjectives());

            World lowWorld = new(2, m, map, new BrainOptions { ForceFullFidelity = true, Seed = lowWorldSeed });
            lowWorld.AddAgent(lowBot.Slot, 1);
            lowWorld.SetGoals(sim.BuildObjectives());

            ObserveFrame observe = new();
            ActFrame highAct = new(), lowAct = new();
            EventBatch events = new();

            for (int t = 0; t < 15 * Simulation.TickHz && highBot.Alive && lowBot.Alive; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                highWorld.OnEvents(events);
                lowWorld.OnEvents(events);
                // Provide each world only its own slot's agent record.
                ObserveFrame obsHigh = CloneForSlot(observe, highBot.Slot);
                ObserveFrame obsLow = CloneForSlot(observe, lowBot.Slot);
                highWorld.Tick(obsHigh, highAct);
                lowWorld.Tick(obsLow, lowAct);
                if (t == 0)
                {
                    highWorld.Agents[0].Spawn.BeatUntil = highWorld.Agents[0].Spawn.ReadyUntil = highWorld.Agents[0].Spawn.LookUntil = 0;
                    lowWorld.Agents[0].Spawn.BeatUntil = lowWorld.Agents[0].Spawn.ReadyUntil = lowWorld.Agents[0].Spawn.LookUntil = 0;
                    highBot.Yaw = swapSides ? MathF.PI : 0f;
                    lowBot.Yaw = swapSides ? 0f : MathF.PI;
                }
                sim.ApplyAct(highAct);
                sim.ApplyAct(lowAct);
            }
            highWorld.Close();
            lowWorld.Close();

            if (!lowBot.Alive && highBot.Alive)
                highWins++;
            else if (!highBot.Alive && lowBot.Alive)
                lowWins++;
        }

        int decided = highWins + lowWins;
        float winRate = decided > 0 ? (float)highWins / decided : 0f;
        Assert.True(decided >= 24 && winRate >= 0.70f,
            $"expected >=70% high-skill duel win rate with >2.0 Skill gap, got {highWins}/{decided} ({winRate:P0})");
    }

    private static ObserveFrame CloneForSlot(ObserveFrame src, int slot)
    {
        ObserveFrame dst = new()
        {
            Tick = src.Tick,
            TimeMs = src.TimeMs,
            EntityCount = src.EntityCount,
            ObserverCount = src.ObserverCount,
        };
        if (dst.Entities.Length < src.EntityCount)
            dst.Entities = new EntityRecord[src.EntityCount];
        Array.Copy(src.Entities, dst.Entities, src.EntityCount);
        for (int i = 0; i < src.AgentCount; i++)
        {
            if (src.Agents[i].Slot == slot)
            {
                dst.Agents[0] = src.Agents[i];
                dst.AgentCount = 1;
                break;
            }
        }
        return dst;
    }

    [Fact]
    public void Qualitative_mood_arcs_on_fire_rager_and_sulker_shape_behaviour_and_loadout()
    {
        GridMap map = OpenArena();
        Manifest manifest = new()
        {
            Title = "mood-test",
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact"] }],
            KitCatalog =
            [
                new ItemSheet { Id = 1, Class = "shotgun", Fire = "semi", Mag = 8, ReloadS = 2.4f, RoundsPerS = 2, RangeM = [2, 18] }.ToKit(),
                new ItemSheet { Id = 2, Class = "sniper", Fire = "semi", Mag = 5, ReloadS = 3.0f, RoundsPerS = 1, RangeM = [20, 120] }.ToKit(),
            ],
        };

        // 1. OnFire after 3 kills in one life, cuts PostKillUntil near zero, clears on death.
        ulong flowSeed = WorldSeedForSlot0(p => p.Archetype == PlayArchetype.Casual);
        World flowWorld = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = flowSeed });
        flowWorld.AddAgent(0, 0);
        Agent flowAgent = flowWorld.Agents[0];

        ObserveFrame observe = new() { Tick = 1, TimeMs = 1000, EntityCount = 2, AgentCount = 1 };
        observe.Entities[0] = new EntityRecord { Id = 10, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 16, Y = 32 };
        observe.Entities[1] = new EntityRecord { Id = 20, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 32, Y = 32 };
        observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 10, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
        ActFrame act = new();
        flowWorld.Tick(observe, act);

        EventBatch kills = new() { Tick = 2, Count = 3 };
        kills.Events[0] = new EventRecord { Kind = EventKind.Death, A = 20, B = 10, C = 1 };
        kills.Events[1] = new EventRecord { Kind = EventKind.Death, A = 20, B = 10, C = 1 };
        kills.Events[2] = new EventRecord { Kind = EventKind.Death, A = 20, B = 10, C = 1 };
        observe.Tick = 2; observe.TimeMs = 2000;
        flowWorld.Tick(observe, act);
        flowWorld.OnEvents(kills);

        Assert.Equal(Mood.OnFire, flowAgent.Social.Mood);
        Assert.True(flowAgent.Combat.PostKillUntil - 2.0 <= 0.30, $"expected near-zero post-kill hesitation in FlowState, got {flowAgent.Combat.PostKillUntil - 2.0:F2}");

        observe.Tick = 3; observe.TimeMs = 2500;
        observe.Entities[0].Flags = EntityFlags.None; // died
        flowWorld.Tick(observe, act);
        Assert.NotEqual(Mood.OnFire, flowAgent.Social.Mood);
        Assert.Equal(0, flowAgent.Social.LifeKills);
        flowWorld.Close();

        // 2. Rager (low Composure) vs Sulker (high Composure) loadout preference shift after quick deaths.
        ulong ragerSeed = WorldSeedForSlot0(p => p.Composure < -0.7f);
        ulong sulkerSeed = WorldSeedForSlot0(p => p.Composure > 0.7f, start: 21);

        int CountPicks(ulong worldSeed, bool forceTilt, int desiredOptionIndex)
        {
            World w = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = worldSeed });
            w.AddAgent(0, 0);
            Agent a = w.Agents[0];
            ChoiceMessage choice = new()
            {
                Slot = 0,
                Kind = "loadout",
                Options =
                [
                    new ChoiceOption { Items = [1], Label = "shotgun" },
                    new ChoiceOption { Items = [2], Label = "sniper" },
                ],
            };
            if (forceTilt)
                a.Social.Mood = a.P.Composure < 0 ? Mood.Reckless : Mood.Sulky;

            int count = 0;
            for (int k = 0; k < 40; k++)
            {
                // Pick fresh option preference each roll (simulate died & swapping loadout).
                a.Gear?.Loadout = -1;
                if (w.OnChoice(choice)?.Option == desiredOptionIndex)
                    count++;
            }
            w.Close();
            return count;
        }

        int ragerShotgun = CountPicks(ragerSeed, forceTilt: true, desiredOptionIndex: 0);
        int sulkerSniper = CountPicks(sulkerSeed, forceTilt: true, desiredOptionIndex: 1);
        Assert.True(ragerShotgun >= 32, $"expected Reckless rager to strongly pick shotgun, got {ragerShotgun}/40");
        Assert.True(sulkerSniper >= 32, $"expected Sulky camper/defender to strongly pick sniper, got {sulkerSniper}/40");
    }
}
