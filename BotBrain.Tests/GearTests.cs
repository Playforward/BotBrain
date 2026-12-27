using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Gear: the loadout choice and each item, brain and sandbox together.</summary>
public sealed class GearTests
{
    private const string Kits = """
        { "regen": false,
          "items": [
            { "id": 2, "class": "sniper" },
            { "id": 10, "class": "heal_tool", "use": "self", "effects": ["heal"], "count": 1, "cooldown_s": 7, "use_s": 1.5, "effect_s": 3, "heal_share": 0.5 },
            { "id": 12, "class": "thrown", "use": "throw", "effects": ["blast"], "count": 2, "fuse_s": 3, "throw_ms": 20, "loft_deg": 10, "blast_m": 9 } ],
          "names": { "10": "first aid" },
          "loadouts": [
            { "label": "rifleman", "items": [1, 12, 10] },
            { "label": "marksman", "items": [2, 10] },
            { "label": "bare", "items": [1] } ] }
        """;

    private static SandboxGear Gear(string json = Kits)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-gear-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        SandboxGear gear = new(file);
        File.Delete(file);
        return gear;
    }

    /// <summary>The brain and the sandbox in one loop, with the loadout choices passed by hand.</summary>
    private static World Run(Simulation sim, int ticks, Action<Simulation, World>? eachTick = null, GoalsMessage? objectives = null, ulong seed = 1)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(objectives ?? sim.BuildObjectives());
        sim.OfferFirstLoadouts();
        Answer(sim, world);
        sim.EquipStanding();
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
        {
            sim.Step();
            Answer(sim, world);
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            eachTick?.Invoke(sim, world);
        }
        return world;
    }

    private static void Answer(Simulation sim, World world)
    {
        foreach (ChoiceMessage choice in sim.PendingChoices)
            if (world.OnChoice(choice) is { } reply)
                sim.ApplyChoice(reply);
        sim.PendingChoices.Clear();
        foreach (PhaseMessage phase in sim.PendingPhases)
            world.OnPhase(phase);
        sim.PendingPhases.Clear();
    }

    private static Simulation Alone(int bots, SandboxGear gear)
    {
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = gear };
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10 + 3 * i, 30), yaw: 0);
        return sim;
    }

    /// <summary>
    /// Item 1: a hurt bot with nobody about patches itself up once (the pack
    /// has one use), after a beat of hesitation, not at once; a bot at full
    /// health never does; and a bot that forgot its gear this life (a human
    /// mistake, a few lives in a hundred) does not either.
    /// </summary>
    [Fact]
    public void A_hurt_bot_heals_itself_in_a_lull_once_and_a_healthy_one_never_does()
    {
        SandboxGear gear = Gear("""
            { "regen": false,
              "items": [ { "id": 10, "class": "heal_tool", "use": "self", "effects": ["heal"], "count": 1, "cooldown_s": 7, "use_s": 1.5, "effect_s": 3, "heal_share": 0.5 } ],
              "loadouts": [ { "label": "medpack", "items": [1, 10] } ] }
            """);
        Simulation sim = Alone(8, gear);
        List<SimPlayer> bots = [.. sim.Players];
        double[] healedAt = new double[bots.Count];
        World world = Run(sim, 15 * Simulation.TickHz, (s, _) =>
        {
            if (s.Tick == 2)
                for (int i = 0; i < 6; i++)
                    bots[i].Health = 20; // six hurt, two at full health
            for (int i = 0; i < bots.Count; i++)
                if (healedAt[i] == 0 && bots[i].HealLeft > 0)
                    healedAt[i] = s.Tick / (double)Simulation.TickHz;
            // A second wound after the one pack is spent: nothing is left to use.
            if (s.Tick == 8 * Simulation.TickHz)
                for (int i = 0; i < 6; i++)
                    bots[i].Health = 20;
        });
        (int uses, int refusals, float given) = gear.Tally.GetValueOrDefault(10);
        Assert.Equal(0, refusals); // the brain's own tally knew the pack was spent
        for (int i = 0; i < bots.Count; i++)
        {
            bool forgot = world.Agents.First(a => a.Slot == bots[i].Slot).Gear!.Forgot;
            if (i >= 6 || forgot)
            {
                Assert.True(healedAt[i] == 0, $"bot {i} (hurt {i < 6}, forgot {forgot}) healed at {healedAt[i]:F2} s");
                continue;
            }
            Assert.True(healedAt[i] > 0.3, $"bot {i} healed at {healedAt[i]:F2} s: no hesitation, or never");
        }
        int remembered = world.Agents.Take(6).Count(a => !a.Gear!.Forgot);
        Assert.Equal(remembered, uses);
        Assert.True(given >= uses * 49f, $"{given} health given back by {uses} uses");
    }

    /// <summary>
    /// The loadout choice: every seat is answered, the picks differ from
    /// player to player (the gun by style, the gear by habit), and most
    /// players keep their loadout from one life to the next.
    /// </summary>
    [Fact]
    public void Bots_pick_loadouts_that_differ_and_mostly_keep_them()
    {
        SandboxGear gear = Gear();
        Simulation sim = new(MapGenerator.Generate(7, 96), 7) { Gear = gear };
        for (int i = 0; i < 24; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = Run(sim, 60 * Simulation.TickHz);
        Assert.Equal(gear.ChoicesSent, gear.ChoicesAnswered);
        Assert.True(gear.LoadoutLives.Count(n => n > 0) >= 2, string.Join(",", gear.LoadoutLives));
        // Keeping: picks that changed the loadout are well under one per choice.
        Assert.True(world.Stats.LoadoutChanges < gear.ChoicesSent * 0.6, $"{world.Stats.LoadoutChanges} changes in {gear.ChoicesSent} choices");
    }

    /// <summary>
    /// Item 2: a teammate goes down a few metres from a bot carrying a
    /// medkit; with nobody shooting, the bot goes over, looks at them, and
    /// revives them. The revived get up where they fell, as a revive and not
    /// a new life (no new loadout, the same life count).
    /// </summary>
    [Fact]
    public void A_bot_with_a_medkit_revives_a_downed_teammate_nearby()
    {
        SandboxGear gear = Gear("""
            { "regen": false,
              "downed": { "bleed_s": 30, "finish_damage": 100, "revive_share": 0.5 },
              "items": [ { "id": 11, "class": "heal_tool", "use": "ally", "effects": ["heal", "revive"], "cooldown_s": 7, "use_s": 1, "effect_s": 8, "heal_share": 1, "reach_m": 2 } ],
              "loadouts": [ { "label": "medic", "items": [1, 11] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = gear };
        List<(SimPlayer Medic, SimPlayer Downed)> pairs = [];
        for (int i = 0; i < 4; i++)
        {
            SimPlayer medic = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10 + 12 * i, 20), yaw: 1.57f);
            SimPlayer downed = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10 + 12 * i, 27), yaw: 0);
            pairs.Add((medic, downed));
        }
        int livesBefore = 0;
        World world = Run(sim, 20 * Simulation.TickHz, (s, w) =>
        {
            if (s.Tick != 3)
                return;
            livesBefore = w.Agents.Where(a => pairs.Any(p => p.Downed.Slot == a.Slot)).Sum(a => a.Spawn.Lives);
            foreach ((_, SimPlayer d) in pairs)
            {
                d.Alive = false;
                d.Downed = true;
                d.Health = 0;
                d.BleedAt = s.Tick / (float)Simulation.TickHz + 30f;
            }
        });
        int medicsWithKit = world.Agents.Count(a => pairs.Any(p => p.Medic.Slot == a.Slot) && !a.Gear!.Forgot);
        Assert.True(gear.Revives >= Math.Min(3, medicsWithKit), $"{gear.Revives} revives by {medicsWithKit} medics with their kit");
        Assert.Equal(gear.Revives, world.Stats.RevivesReceived);
        Assert.Equal(gear.Revives, pairs.Count(p => p.Downed.Alive));
        // Back with half their health, or more: a medic tops a hurt teammate up once its kit is ready again.
        Assert.All(pairs.Where(p => p.Downed.Alive), p => Assert.True(p.Downed.Health >= 49f, $"revived at {p.Downed.Health}"));
        // Revived, not respawned: the lives count of the downed did not move.
        Assert.Equal(livesBefore, world.Agents.Where(a => pairs.Any(p => p.Downed.Slot == a.Slot)).Sum(a => a.Spawn.Lives));
    }

    /// <summary>The sandbox refuses a revive out of the kit's reach, as a game does.</summary>
    [Fact]
    public void A_revive_out_of_reach_is_refused()
    {
        SandboxGear gear = Gear("""
            { "regen": false, "downed": { "bleed_s": 30 },
              "items": [ { "id": 11, "use": "ally", "effects": ["heal", "revive"], "reach_m": 2 } ],
              "loadouts": [ { "items": [1, 11] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = gear };
        SimPlayer medic = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 20));
        SimPlayer downed = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 30));
        downed.Alive = false;
        downed.Downed = true;
        List<EventRecord> events = [];
        gear.Use(medic, new CommandRecord { Slot = (ushort)medic.Slot, Kind = CommandKind.UseItem, Id = 11, TargetEntity = downed.Id }, 1f, sim.Players, events, sim.Map);
        Assert.True(downed.Downed);
        Assert.Empty(events);
        Assert.Equal(1, gear.Tally[11].Refused);
    }

    /// <summary>
    /// Item 3: a structure of the team breaks; the bots carrying a repair
    /// kit notice after a while (not the instant it breaks), go there and
    /// hold the kit on it until it is whole. The other team does not.
    /// </summary>
    [Fact]
    public void Engineers_notice_a_broken_structure_go_there_and_repair_it()
    {
        SandboxGear gear = Gear("""
            { "regen": false,
              "items": [ { "id": 14, "class": "repair_tool", "use": "structure", "effects": ["repair"], "cooldown_s": 0.5, "reach_m": 2 } ],
              "loadouts": [ { "label": "engineer", "items": [1, 14] } ],
              "structures": [ { "id": 900, "x": 40, "y": 40, "z": 0, "team": 0, "radius": 2.5, "repair_s": 8, "min_repair_s": 4, "break_at": [2] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = gear };
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(15 + 4 * i, 20), yaw: 0);
        sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(50, 55), yaw: 0); // the other side's: not its structure
        float firstWork = 0;
        World world = Run(sim, 60 * Simulation.TickHz, (s, _) =>
        {
            if (firstWork == 0 && gear.Structures[0].RepairSeconds > 0)
                firstWork = s.Tick / (float)Simulation.TickHz;
        });
        SandboxGear.StructureState structure = gear.Structures[0];
        Assert.Equal(1, structure.Breaks);
        int withKit = world.Agents.Count(a => a.Team == 0 && !a.Gear!.Forgot);
        if (withKit == 0)
            return; // every engineer forgot the kit this life (a few lives in a hundred each)
        Assert.True(structure.Repairs == 1, $"integrity {structure.Integrity}, worked on {structure.RepairSeconds:F1} s; goals {string.Join(", ", world.Agents.Select(x => x.Goal))}");
        Assert.Equal(1f, structure.Integrity);
        Assert.True(firstWork >= 2 + 3, $"work began {firstWork - 2:F1} s after the break: too quick to have noticed");
        Assert.True(world.Stats.RepairTicks > 0);
        Assert.Equal(0, world.Agents.Where(a => a.Team == 1).Sum(a => a.Goal == Goal.Repair ? 1 : 0));
    }

    private const string Throwables = """
        { "regen": false, "damage": { "12": 200 },
          "items": [
            { "id": 12, "class": "thrown", "use": "throw", "effects": ["blast"], "count": 2, "fuse_s": 3, "throw_ms": 20, "loft_deg": 10, "blast_m": 9, "blast_half_m": 5, "targets": ["person"] },
            { "id": 13, "class": "thrown", "use": "throw", "effects": ["smoke"], "count": 2, "fuse_s": 5, "throw_ms": 20, "loft_deg": 10, "area_m": 8, "effect_s": 30 },
            { "id": 17, "class": "thrown", "use": "throw", "effects": ["blind"], "count": 2, "fuse_s": 3, "throw_ms": 23, "loft_deg": 10, "blast_m": 40, "effect_s": 10 } ],
          "loadouts": [ { "label": "frags", "items": [1, 12] }, { "label": "smoke", "items": [1, 13] } ] }
        """;

    /// <summary>Item 4: two enemies together in range draw a frag, aimed near them (the hand scatters it), never with a teammate in the blast.</summary>
    [Fact]
    public void A_bot_throws_a_frag_at_enemies_bunched_together()
    {
        SandboxGear gear = Gear(Throwables);
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Gear = gear };
        List<SimPlayer> throwers = [.. Enumerable.Range(0, 4).Select(i => sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 14 + 8 * i), yaw: 0))];
        SimPlayer a = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(30, 30)), b = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(31.5f, 31));
        List<(Vector3 At, Vector2[] Allies)> landed = [];
        World world = Run(sim, 15 * Simulation.TickHz, (s, _) =>
        {
            a.Health = b.Health = 100; // they stand there to be thrown at
            a.Alive = b.Alive = true;
            foreach (SandboxGear.SimThrown t in gear.Thrown)
                if (!landed.Any(x => x.At == t.To))
                    landed.Add((t.To, [.. throwers.Select(tr => tr.Position)]));
        });
        Assert.True(gear.Throws >= 1, "nobody threw a frag at two enemies standing together");
        Assert.True(world.Stats.FragsAtClump >= 1, "the throw was not aimed at the clump");
        Assert.All(landed, item => Assert.True(Vector2.Distance(new Vector2(item.At.X, item.At.Y), new Vector2(30.7f, 30.5f)) < 9f, $"landed at {item.At}"));
        Assert.All(landed, item => Assert.All(item.Allies, pos => Assert.True(Vector2.Distance(new Vector2(item.At.X, item.At.Y), pos) > 9f)));
    }

    /// <summary>
    /// 2026-11-26: one enemy in the open is shot, not
    /// grenaded. A lone enemy ahead of four throwers draws fire, no frag.
    /// </summary>
    [Fact]
    public void A_lone_enemy_in_the_open_is_shot_not_grenaded()
    {
        SandboxGear gear = Gear(Throwables);
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Gear = gear };
        List<SimPlayer> bots = [.. Enumerable.Range(0, 4).Select(i => sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 14 + 8 * i), yaw: 0))];
        SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(32, 30));
        int shots = 0;
        Run(sim, 15 * Simulation.TickHz, (_, _) =>
        {
            enemy.Alive = true;
            enemy.Health = 100;
            shots = bots.Sum(b => b.Shots);
        });
        Assert.True(shots > 0, "the lone enemy in the open was never shot");
        Assert.Equal(0, gear.Throws);
    }

    /// <summary>
    /// 2026-11-26: an objective held by the other side, with
    /// defenders on it, is a frag target by its area, not by a seen enemy.
    /// The frags land on the objective, and the brain says they were aimed
    /// there (not just at the two defenders standing together).
    /// </summary>
    [Fact]
    public void A_bot_throws_a_frag_onto_a_defended_objective_area()
    {
        SandboxGear gear = Gear(Throwables);
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Gear = gear };
        List<Vector2> spots = [new(18, 36), new(18, 40), new(18, 44), new(16, 38), new(16, 42), new(20, 40)];
        List<SimPlayer> bots = [.. spots.Select(p => sim.AddPlayer(PlayerKind.Bot, 0, p, yaw: 0))];
        SimPlayer a = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(48, 39)), b = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(49, 41));
        GoalsMessage objectives = new()
        {
            Goals = [new InteractTargetGoal { Id = 7, X = 48, Y = 40, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }],
        };
        List<Vector3> landed = [];
        World world = Run(sim, 25 * Simulation.TickHz, (_, _) =>
        {
            for (int i = 0; i < bots.Count; i++)
            {
                bots[i].Position = spots[i];
                bots[i].Velocity = default;
                bots[i].Yaw = 0;
            }
            a.Alive = b.Alive = true;
            a.Health = b.Health = 100;
            foreach (SandboxGear.SimThrown t in gear.Thrown)
                if (t.Spec.Id == 12 && !landed.Contains(t.To))
                    landed.Add(t.To);
        }, objectives);
        Assert.True(world.Stats.FragsAtPushObjective > 0,
            $"frag aims: clump {world.Stats.FragsAtClump}, our objective {world.Stats.FragsAtOurObjective}, push {world.Stats.FragsAtPushObjective}");
        Assert.True(landed.Count > 0, "no frag landed");
        Assert.All(landed, at => Assert.True(Vector2.Distance(new Vector2(at.X, at.Y), new Vector2(48, 40)) < 12f, $"landed at {at}"));
    }

    /// <summary>
    /// 2026-11-26: the "never with a teammate in the blast"
    /// guard stays strict away from objectives, and is imperfect near one
    /// (people walked into their own side's grenades) [guess]. Same geometry both times: a mate stands near the enemy pair;
    /// with an objective there, a frag goes anyway, by the objective's area.
    /// </summary>
    [Fact]
    public void The_blast_guard_is_strict_away_from_objectives_and_loose_at_one()
    {
        const int ticks = 25 * Simulation.TickHz;
        List<Vector2> spots = [new(18, 30), new(20, 32), new(20, 28), new(22, 30), new(35, 35)];

        (World World, int Frags) Away()
        {
            SandboxGear gear = Gear(Throwables);
            Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Gear = gear };
            List<SimPlayer> bots = [.. spots.Select(p => sim.AddPlayer(PlayerKind.Bot, 0, p, yaw: 0))];
            SimPlayer a = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(35, 30)), b = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(36, 30));
            World world = Run(sim, ticks, (_, _) =>
            {
                for (int i = 0; i < bots.Count; i++)
                {
                    bots[i].Position = spots[i];
                    bots[i].Velocity = default;
                    bots[i].Yaw = 0;
                }
                a.Alive = b.Alive = true;
                a.Health = b.Health = 100;
            });
            return (world, (int)world.Stats.FragsAtClump);
        }

        (World World, int Frags) AtObjective()
        {
            SandboxGear gear = Gear(Throwables);
            Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Gear = gear };
            List<SimPlayer> bots = [.. spots.Select(p => sim.AddPlayer(PlayerKind.Bot, 0, p, yaw: 0))];
            SimPlayer a = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(35, 30)), b = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(36, 30));
            GoalsMessage objectives = new()
            {
                Goals = [new InteractTargetGoal { Id = 8, X = 35.5f, Y = 30, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }],
            };
            World world = Run(sim, ticks, (_, _) =>
            {
                for (int i = 0; i < bots.Count; i++)
                {
                    bots[i].Position = spots[i];
                    bots[i].Velocity = default;
                    bots[i].Yaw = 0;
                }
                a.Alive = b.Alive = true;
                a.Health = b.Health = 100;
            }, objectives);
            return (world, (int)world.Stats.FragsAtPushObjective);
        }

        (World away, int awayFrags) = Away();
        Assert.Equal(0, awayFrags); // a mate 5 m from the pair vetoes every frag away from an objective
        (World near, int nearFrags) = AtObjective();
        Assert.True(nearFrags > 0, $"near the objective the mate in the blast vetoed every frag too (away {away.Stats.FragsAtClump})");
        Assert.True(near.Stats.FragsAtPushObjective > 0);
    }

    /// <summary>Item 4: a grenade lands beside bots; they take it in (a reaction time) and get clear of the blast before it goes off.</summary>
    [Fact]
    public void Bots_run_from_a_grenade_landing_next_to_them()
    {
        SandboxGear gear = Gear(Throwables);
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Gear = gear };
        // 2026-12-08: spaced 12 m apart along y so each bot's away step (-x from +1.5 m grenade)
        // does not run into a neighbor's 9 m blast (previously 6 m along y=30 relied on s3 not spotting the dummy at (60,60)).
        List<SimPlayer> bots = [.. Enumerable.Range(0, 4).Select(i => sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 12 + 12 * i), yaw: 0))];
        SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(60, 60));
        Run(sim, 5 * Simulation.TickHz, (s, _) =>
        {
            if (s.Tick == 30)
                foreach (SimPlayer b in bots)
                    gear.Thrown.Add(new SandboxGear.SimThrown { Id = 90000 + b.Id, Spec = gear.Item(12)!, By = enemy,
                        From = new Vector3(b.Position + new Vector2(1.5f, 0), b.Z), To = new Vector3(b.Position + new Vector2(1.5f, 0), b.Z),
                        ThrownAt = s.Tick / 30f, LandAt = s.Tick / 30f, GoesOffAt = s.Tick / 30f + 3f });
        });
        Assert.True(gear.Explosions >= 4);
        int clear = bots.Count(b => b.Alive && b.Health > 60);
        Assert.True(clear >= 3, $"only {clear} of 4 got clear: health {string.Join(", ", bots.Select(b => b.Health))}");
    }

    /// <summary>Items 6 and 8: a smoke cloud between a bot and an enemy hides the enemy; a flash it faces blinds it for a while.</summary>
    [Fact]
    public void Smoke_hides_and_a_flash_blinds()
    {
        int firedAfterSmoke = 0;
        for (ulong seed = 1; seed <= 8; seed++)
        {
            SandboxGear gear = Gear(Throwables);
            Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), seed) { Gear = gear };
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(15, 30), yaw: 0);
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(40, 30));
            gear.Areas.Add(new SandboxGear.SimArea { Id = 80000, Spec = gear.Item(13)!, By = enemy, At = new Vector3(27, 30, sim.Map.GroundAt(new Vector2(27, 30))), Until = 6f });
            int shotsInSmoke = 0;
            World world = Run(sim, 12 * Simulation.TickHz, (s, _) =>
            {
                enemy.Health = 100;
                enemy.Alive = true;
                if (s.Tick < 5 * Simulation.TickHz)
                    shotsInSmoke = bot.Shots;
            }, seed: seed + 8);
            Assert.Equal(0, shotsInSmoke);
            if (bot.Shots > 0)
                firedAfterSmoke++;

            if (seed == 1)
            {
                // A flash in front of it: blinded, then sight comes back.
                Agent agent = world.Agents[0];
                EventBatch flash = new() { Tick = sim.Tick };
                Vector2 inFront = bot.Position + 5f * new Vector2(MathF.Cos(bot.Yaw), MathF.Sin(bot.Yaw));
                flash.Add(new EventRecord { Kind = EventKind.Explosion, A = enemy.Id, C = 17, X = inFront.X, Y = inFront.Y, Z = bot.Z, Value = 40 });
                world.OnEvents(flash);
                Assert.True(agent.Gear!.BlindUntil > sim.Tick / 30.0, "a flash in its face did not blind it");
                Assert.True(world.Stats.Blinded >= 1);
                world.Close();
            }
            else
                world.Close();
        }
        Assert.True(firedAfterSmoke >= 4, $"only {firedAfterSmoke}/8 bots fought once the smoke cleared");
    }

    /// <summary>Item 5, at people (2026-11-22): enemies bunched together draw a rocket; it flies along the bot's own aim and goes off near them, not at point blank.</summary>
    [Fact]
    public void A_bot_fires_its_launcher_at_enemies_bunched_together()
    {
        SandboxGear gear = Gear("""
            { "regen": false, "damage": { "15": 200 },
              "items": [ { "id": 15, "class": "launcher", "use": "aim_fire", "effects": ["blast"], "count": 3, "projectile_ms": 80, "blast_m": 5, "blast_half_m": 2, "reload_s": 3,
                           "targets": ["person", "vehicle", "structure"] } ],
              "loadouts": [ { "label": "heavy", "items": [1, 15] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Gear = gear };
        for (int i = 0; i < 4; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(8, 14 + 8 * i), yaw: 0);
        SimPlayer a = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(40, 30)), b = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(41.5f, 31));
        List<Vector3> hits = [];
        Run(sim, 20 * Simulation.TickHz, (s, _) =>
        {
            a.Health = b.Health = 100;
            a.Alive = b.Alive = true;
            foreach (SandboxGear.SimThrown t in gear.Thrown)
                if (t.Spec.Id == 15 && !hits.Contains(t.To))
                    hits.Add(t.To);
        });
        Assert.True(gear.RocketsFired >= 1, "nobody fired at two enemies standing together");
        Assert.True(hits.Count(h => Vector2.Distance(new Vector2(h.X, h.Y), new Vector2(40.7f, 30.5f)) < 8f) >= hits.Count / 2,
            $"rockets went off at {string.Join("; ", hits)}");
    }

    /// <summary>
    /// 2026-12-15 (from a live match: "deadly accurate with them"): a rocket at
    /// one person standing 32 m off misses as a person's does: some go off
    /// on the target, many sail past, not nearly all dead on.
    /// </summary>
    [Fact]
    public void A_rocket_at_one_person_misses_by_a_persons_margin()
    {
        List<float> misses = [];
        for (ulong seed = 1; seed <= 16; seed++)
        {
            SandboxGear gear = Gear("""
                { "regen": false, "damage": { "15": 200 },
                  "items": [ { "id": 15, "class": "launcher", "use": "aim_fire", "effects": ["blast"], "count": 6, "projectile_ms": 80, "blast_m": 5, "blast_half_m": 2, "reload_s": 3,
                               "targets": ["person", "vehicle", "structure"] } ],
                  "loadouts": [ { "label": "heavy", "items": [1, 15] } ] }
                """);
            Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), seed) { Gear = gear };
            for (int i = 0; i < 4; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(8, 14 + 8 * i), yaw: 0);
            SimPlayer target = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(40, 30));
            HashSet<Vector3> seen = [];
            Run(sim, 40 * Simulation.TickHz, (s, _) =>
            {
                target.Health = 100;
                target.Alive = true;
                foreach (SandboxGear.SimThrown t in gear.Thrown)
                    if (t.Spec.Id == 15 && seen.Add(t.To))
                        misses.Add(Vector2.Distance(new Vector2(t.To.X, t.To.Y), new Vector2(40, 30)));
            }, seed: seed);
        }
        // The sandbox's rocket goes off by anyone it passes close to, else flies on: a miss lands well behind.
        // Without the miss (before 2026-12-15) 6 of 7 went off within 1 m; with it about half do [guess at the bars].
        string all = string.Join(", ", misses.Select(m => m.ToString("F1")));
        Assert.True(misses.Count >= 6, $"only {misses.Count} rockets at a lone standing enemy over 16 matches: {all}");
        float dead = misses.Count(m => m < 1f) / (float)misses.Count;
        Assert.InRange(dead, 0.15f, 0.7f);
    }

    /// <summary>
    /// Giving up while downed (2026-11-22): with no teammate near who
    /// could revive, a downed bot gives up after a short think (1–3 s), not
    /// at once; with a medic beside it, it waits and is got up.
    /// </summary>
    [Fact]
    public void A_downed_bot_gives_up_when_no_medic_is_near_and_waits_when_one_is()
    {
        SandboxGear gear = Gear("""
            { "regen": false, "downed": { "bleed_s": 30 },
              "items": [ { "id": 11, "use": "ally", "effects": ["heal", "revive"], "cooldown_s": 7, "use_s": 1, "effect_s": 8, "heal_share": 1, "reach_m": 2 } ],
              "loadouts": [ { "label": "bare", "items": [1] }, { "label": "medic", "items": [1, 11] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = gear };
        SimPlayer alone = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 10), yaw: 0);
        SimPlayer lonelyMate = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(13, 10), yaw: 0);
        SimPlayer covered = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(50, 50), yaw: 0);
        SimPlayer medic = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(50, 56), yaw: 0);
        float gaveUpAt = 0;
        World world = Run(sim, 12 * Simulation.TickHz, (s, w) =>
        {
            if (s.Tick == 2)
            {
                // Everyone on the first team bare, the second team's helper a medic.
                foreach (SimPlayer p in new[] { alone, lonelyMate, covered })
                    p.Loadout = 0;
                medic.Loadout = 1;
                s.EquipStanding();
                foreach (Agent a in w.Agents)
                    w.OnChoice(new ChoiceMessage { Slot = a.Slot, Kind = "loadout", Options = gear.File.Loadouts, Current = a.Slot == medic.Slot ? 1 : 0 });
            }
            if (s.Tick == 5)
                foreach (SimPlayer d in new[] { alone, covered })
                {
                    d.Alive = false;
                    d.Downed = true;
                    d.Health = 0;
                    d.BleedAt = s.Tick / 30f + 30f;
                }
            if (gaveUpAt == 0 && s.GaveUp > 0)
                gaveUpAt = s.Tick / 30f;
        });
        Assert.True(gaveUpAt > 5 / 30f + 0.9f && gaveUpAt < 5 / 30f + 3.5f, $"gave up at {gaveUpAt:F2} s");
        Assert.True(sim.GaveUp >= 1);
        bool medicHasKit = world.Agents.First(a => a.Slot == medic.Slot).Gear is { Forgot: false } g && g.Carried.Count > 0;
        if (medicHasKit)
            Assert.True(covered.Alive && !covered.Downed, "the bot with a medic beside it was not got up");
    }

    /// <summary>
    /// The next wave is close, and a medic is already running to it: it waits for the medic. Without one on the way it
    /// goes with the wave, a medic standing near or not.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void With_the_wave_close_a_downed_bot_waits_only_for_a_medic_already_on_the_way(bool coming)
    {
        SandboxGear gear = Gear("""
            { "regen": false, "downed": { "bleed_s": 30 },
              "items": [ { "id": 11, "use": "ally", "effects": ["heal", "revive"], "cooldown_s": 7, "use_s": 1, "effect_s": 8, "heal_share": 1, "reach_m": 2 } ],
              "loadouts": [ { "label": "medic", "items": [1, 11] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = gear };
        SimPlayer hurt = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 30), yaw: 0);
        SimPlayer medic = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(18, 30), yaw: 0);
        World world = Run(sim, 5 * Simulation.TickHz, (s, w) =>
        {
            if (s.Tick < 5)
                return;
            Agent doctor = w.Agents.First(a => a.Slot == medic.Slot), patient = w.Agents.First(a => a.Slot == hurt.Slot);
            if (s.Tick == 5)
            {
                hurt.Alive = false;
                hurt.Downed = true;
                hurt.Health = 0;
                hurt.BleedAt = s.Tick / 30f + 30f;
                w.OnPhase(new PhaseMessage { Phase = "downed", Slot = hurt.Slot, RespawnInS = 4f });
            }
            // The medic's mind is made up for it, and it is held where it stands: only what the patient makes of it is looked at.
            doctor.Goal = coming ? Goal.Assist : Goal.Hold;
            doctor.Work.AssistEntity = coming ? patient.EntityId : 0;
            medic.Position = new Vector2(18, 30);
        });
        Assert.Equal(coming ? 0 : 1, world.Stats.GaveUp);
        Assert.Equal(coming ? 0 : 1, world.Stats.GaveUpForWave);
    }

    /// <summary>With no gear the sandbox offers no loadout and the brain never makes a gear state (the baseline is untouched).</summary>
    [Fact]
    public void Without_gear_nothing_is_offered_and_nothing_is_used()
    {
        Simulation sim = new(MapGenerator.Generate(5, 64), 5);
        for (int i = 0; i < 6; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = Run(sim, 10 * Simulation.TickHz);
        Assert.Empty(world.Stats.GearUses);
        Assert.Equal(0, world.Stats.LoadoutChanges);
        Assert.All(world.Agents, a => Assert.Null(a.Gear));
    }

    [Fact]
    public void Flash_with_area_radius_only_still_blinds_a_facing_bot()
    {
        SandboxGear gear = Gear("""
            { "regen": false,
              "items": [
                { "id": 17, "class": "thrown", "use": "throw", "effects": ["blind"], "count": 2, "fuse_s": 2, "throw_ms": 20, "loft_deg": 10, "area_m": 10, "effect_s": 3 } ],
              "loadouts": [ { "label": "rifleman", "items": [1, 17] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 1) { Gear = gear };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(15, 30), yaw: 0);
        SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(40, 30));
        World world = Run(sim, 5, seed: 1);
        Agent agent = world.Agents[0];
        Vector2 inFront = bot.Position + 6f * new Vector2(MathF.Cos(bot.Yaw), MathF.Sin(bot.Yaw));
        EventBatch flash = new() { Tick = sim.Tick };
        flash.Add(new EventRecord { Kind = EventKind.Explosion, A = enemy.Id, C = 17, X = inFront.X, Y = inFront.Y, Z = bot.Z, Value = 10 });
        world.OnEvents(flash);
        Assert.True(agent.Gear!.BlindUntil > sim.Tick / 30.0);
        Assert.True(world.Stats.Blinded >= 1);
        world.Close();
    }
}
