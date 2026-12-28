using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Vehicles and structures fought over (ShooterModule.Armour.cs, 2026-12-01): main
/// guns and launchers at the other side's vehicles, repair kits on one's
/// own, charges set on and pulled off structures, and leaders' strikes on the
/// other side's structure. Brain and sandbox together on an open field.
/// </summary>
public sealed class ArmourTests
{
    /// <summary>
    /// APCs of the reference game's shape (the command-post mode's): a driver, the
    /// main gun, passengers; 200 health, ArmorType 5 (rating 65, coverage 0.95)
    /// [data]; the main gun's vehicle damage 114 and the rocket's 1100 [data].
    /// </summary>
    private static SandboxVehicles Apcs(Simulation sim, params (float X, float Y, byte Team, float YawDeg)[] placed)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-armour-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        string places = string.Join(", ", placed.Select(p => $$"""{ "class": 0, "team": {{p.Team}}, "x": {{p.X}}, "y": {{p.Y}}, "yaw_deg": {{p.YawDeg}}, "eye_m": 2.6 }"""));
        File.WriteAllText(file, $$"""
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive" }, { "role": "gunner", "mode": "turret", "gun": 0 }, { "role": "passenger", "mode": "ride", "count": 4 } ],
                "guns": [ { "items": [200], "yaw_deg": null, "pitch_deg": [-11.5, 57.3], "shots_to_overheat": 12, "cool_s": 2, "overheat_s": 5 } ],
                "drive": { "top_speed_ms": 15, "reverse_speed_ms": 5, "accel_ms2": 3, "brake_ms2": 6, "turn_radius_m": 8, "max_yaw_deg_s": 50, "length_m": 6.3, "width_m": 3 } } ],
              "items": [ { "id": 200, "class": "lmg", "fire": "auto", "mag": 250, "rounds_per_s": 2.22, "range_m": [0, 300], "targets": ["person", "vehicle"] } ],
              "guns_sim": { "200": { "damage": 125, "vehicle_damage": 114, "refire_s": 0.45, "cone_min": 0.3, "cone_max": 1.0, "per_shot": 0.01, "recover": 4 } },
              "armor_sim": { "0": { "rating": 65, "prevention": 1, "coverage": [0.95, 0.95, 0.95, 0.95] } },
              "blast_vehicle_sim": { "15": 1100 },
              "placed": [ {{places}} ] }
            """);
        SandboxVehicles vehicles = new(file, sim.Map);
        File.Delete(file);
        return vehicles;
    }

    private static SandboxGear Gear(string json)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-armour-gear-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        SandboxGear gear = new(file);
        File.Delete(file);
        return gear;
    }

    private const string Launchers = """
        { "regen": false, "damage": { "15": 200 },
          "items": [ { "id": 15, "class": "launcher", "use": "aim_fire", "effects": ["blast"], "count": 3, "projectile_ms": 80, "blast_m": 5, "blast_half_m": 2, "reload_s": 3,
                       "targets": ["person", "vehicle", "structure"] } ],
          "loadouts": [ { "label": "heavy", "items": [1, 15] } ] }
        """;

    private const string RepairKits = """
        { "regen": false,
          "items": [ { "id": 14, "class": "repair_tool", "use": "structure", "effects": ["repair"], "cooldown_s": 0.5, "reach_m": 2 } ],
          "loadouts": [ { "label": "engineer", "items": [1, 14] } ] }
        """;

    /// <summary>A structure of <paramref name="team"/> the other side can set a charge on (the mortar battery, with a short fuse).</summary>
    private static InteractObjectives Battery(float x, float y, int team, float fuse = 6f)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-armour-obj-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, $$"""
            { "objectives": [],
              "structures": [ { "id": 3, "name": "Mortar", "x": {{x}}, "y": {{y}}, "z": 0, "radius": 2.5, "team": {{team}},
                                "arm_s": 3.5, "fuse_s": {{fuse}}, "defuse_s": 2.5, "repair_s": 20, "min_repair_s": 10, "strike_m": 15, "strikes_off_when_down": true } ] }
            """);
        InteractObjectives objectives = new(file);
        File.Delete(file);
        return objectives;
    }

    private static World Run(Simulation sim, int ticks, Action<int, Simulation, World>? eachTick = null, ulong seed = 1, bool leaders = false, TuningProfile? tuning = null)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning ?? new TuningProfile() });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
        {
            Persona persona = world.AddAgent(seat.Slot, seat.Team);
            if (leaders)
                sim.SetLeadership(seat.Slot, persona.Leadership);
        }
        world.SetGoals(sim.BuildObjectives());
        if (sim.Gear is not null)
        {
            sim.OfferFirstLoadouts();
            Answer(sim, world);
            sim.EquipStanding();
        }
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
        {
            eachTick?.Invoke(t, sim, world);
            sim.Step();
            Answer(sim, world);
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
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

    private static Simulation Field(int size = 64, ulong seed = 5) => new(MapGenerator.Generate(5, size, buildings: false), seed);

    /// <summary>
    /// A gunner at an APC's main gun, no person in sight, an enemy APC
    /// standing 25 m off: the gun is laid on the hull and fires, and the
    /// enemy APC is worn down through its armour (5.7 a round of its 200).
    /// </summary>
    [Fact]
    public void A_gunner_lays_the_main_gun_on_an_enemy_apc_and_wears_it_down()
    {
        Simulation sim = Field();
        sim.Vehicles = Apcs(sim, (40, 32, 1, 180), (15, 32, 0, 0));
        SimPlayer gunner = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(43, 32), yaw: MathF.PI);
        SandboxVehicles.Put(gunner, sim.Vehicles.All[0], 1);
        World world = Run(sim, 25 * Simulation.TickHz);
        SandboxVehicles.SimVehicle enemy = sim.Vehicles.All[1];
        Assert.True(sim.Vehicles.GunVehicleHits >= 5, $"{sim.Vehicles.GunVehicleHits} hits on the APC of {sim.Vehicles.GunShots} shots; brain fired {world.Stats.GunVehicleFireSeconds:F1} s of {world.Stats.GunVehicleSeconds:F1} s laid on it");
        Assert.True(enemy.Health < 200 - 25, $"the enemy APC has {enemy.Health:F0} of 200");
        Assert.Equal(200f, sim.Vehicles.All[0].Health);
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// Launcher carriers who see an enemy APC in reach bring the launcher up
    /// and fire at it, nearly every time (people kept rockets for vehicles):
    /// rockets stop at the hull and take 55 of its 200 each.
    /// </summary>
    [Fact]
    public void Launcher_carriers_fire_at_an_enemy_apc_they_see()
    {
        Simulation sim = Field();
        sim.Gear = Gear(Launchers);
        sim.Vehicles = Apcs(sim, (42, 32, 1, 90));
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 24 + 8 * i), yaw: 0);
        World world = Run(sim, 20 * Simulation.TickHz);
        SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
        Assert.True(world.Stats.RocketsAtVehicles >= 2, $"{world.Stats.RocketsAtVehicles} launchers raised at the APC; {sim.Gear.RocketsFired} rockets fired");
        Assert.True(sim.Vehicles.BlastVehicleHits >= 2, $"{sim.Vehicles.BlastVehicleHits} rockets hit the APC; its health {apc.Health:F0}");
        Assert.True(apc.Health < 200 - 100 || sim.Vehicles.DestroyedOf[1] > 0, $"APC health {apc.Health:F0}, destroyed {sim.Vehicles.DestroyedOf[1]}");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// A rocket at a vehicle far off carries a person's miss too (a live match,
    /// 2026-12-21: every turret was down within two minutes): some sail past,
    /// most still hit something that big.
    /// </summary>
    [Fact]
    public void Rockets_at_a_far_vehicle_sometimes_miss()
    {
        int fired = 0, hit = 0;
        for (ulong seed = 1; seed <= 8; seed++)
        {
            Simulation sim = Field(96, seed);
            sim.Gear = Gear(Launchers);
            sim.Vehicles = Apcs(sim, (82, 48, 1, 90));
            for (int i = 0; i < 3; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 40 + 8 * i), yaw: 0);
            Run(sim, 12 * Simulation.TickHz, seed: seed); // other people each time: with one seed it was the same three rockets, eight times over
            fired += sim.Gear.RocketsFired;
            hit += sim.Vehicles.BlastVehicleHits;
        }
        Assert.True(fired >= 10, $"{fired} rockets fired");
        Assert.InRange(hit / (float)fired, 0.3f, 0.95f);
    }

    /// <summary>
    /// An APC of its own stands between the launchers and the enemy's (2026-12-27: live, some rockets went into their own):
    /// nobody fires through it. With the rule off some do. With the way clear they fire as before (the test above).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void No_rocket_is_fired_through_a_vehicle_of_its_own(bool rule)
    {
        int through = 0, withheld = 0;
        for (ulong seed = 1; seed <= 4; seed++)
        {
            Simulation sim = Field(96, seed);
            sim.Gear = Gear(Launchers);
            sim.Vehicles = Apcs(sim, (76, 48, 1, 90), (40, 48, 0, 90));
            for (int i = 0; i < 3; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 44 + 4 * i), yaw: 0);
            HashSet<uint> seen = [];
            World world = Run(sim, 15 * Simulation.TickHz, (_, s, _) => through += ThroughOwn(s, seen, 0), seed: seed, tuning: Mind(rule));
            withheld += (int)world.Stats.RocketsWithheld;
        }
        Assert.Equal(rule, through == 0);
        Assert.Equal(rule, withheld > 0);
    }

    /// <summary>
    /// An APC of its own drives into the way when the launcher is up already: the shot waits, and the launcher is put away.
    /// Once it has gone by, they fire.
    /// </summary>
    [Fact]
    public void A_raised_launcher_waits_for_a_vehicle_of_its_own_to_pass()
    {
        long held = 0;
        int through = 0, fired = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            Simulation sim = Field(96, seed);
            sim.Gear = Gear(Launchers);
            sim.Vehicles = Apcs(sim, (76, 48, 1, 90), (44, 8, 0, 90));
            SandboxVehicles.SimVehicle own = sim.Vehicles.All[1];
            for (int i = 0; i < 2; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 46 + 4 * i), yaw: 0);
            HashSet<uint> seen = [];
            int stands = 0;
            World world = Run(sim, 30 * Simulation.TickHz, (_, s, w) =>
            {
                // Into the way as soon as one is up, once a match, for three seconds.
                if (stands is 0 && w.Agents.Any(a => a.Gear is { RocketItem: >= 0, RocketFireUntil: 0 }) || stands is > 0 and < 90)
                    stands++;
                own.Position = own.Position with { Y = stands is > 0 and < 90 ? 48 : 8 };
                if (own.Motion is { } motion)
                    (motion.Position, motion.Speed) = (own.Position, 0f);
                through += ThroughOwn(s, seen, 0);
            }, seed: seed);
            held += world.Stats.RocketsHeld;
            fired += sim.Gear.RocketsFired;
        }
        Assert.Equal(0, through);
        Assert.True(held >= 3, $"held {held} times");
        Assert.True(fired >= 6, $"fired {fired}");
    }

    private static TuningProfile Mind(bool friends)
    {
        TuningProfile tuning = new();
        tuning.Gear.RocketsMindFriends = friends;
        return tuning;
    }

    /// <summary>Rockets just fired that go off at a vehicle of the shooter's side, or pass right through where it stands.</summary>
    private static int ThroughOwn(Simulation sim, HashSet<uint> seen, byte team)
    {
        int n = 0;
        foreach (SandboxGear.SimThrown rocket in sim.Gear!.Thrown)
            if (rocket.Spec.Id == 15 && seen.Add(rocket.Id) && rocket.By.Team == team
                && sim.Vehicles!.All.Any(v => v.Team == team && v.Alive && (Vector2.Distance(new(rocket.To.X, rocket.To.Y), new(v.Position.X, v.Position.Y)) < 4f
                    || ShooterModule.Meets(rocket.From, rocket.To, v.Position, 1.5f, 2.5f))))
                n++;
        return n;
    }

    /// <summary>
    /// A damaged APC of their own side, standing: the engineers notice after
    /// a beat, walk to its side and hold the kit on it until it is whole. The
    /// other side does not repair it.
    /// </summary>
    [Fact]
    public void Engineers_repair_their_sides_damaged_apc()
    {
        Simulation sim = Field();
        sim.Gear = Gear(RepairKits);
        sim.Vehicles = Apcs(sim, (40, 40, 0, 0));
        sim.Vehicles.All[0].Health = 70;
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12 + 4 * i, 18), yaw: 0);
        World world = Run(sim, 45 * Simulation.TickHz);
        SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
        if (world.Agents.All(a => a.Gear!.Forgot))
            return; // every engineer forgot the kit this life (a few lives in a hundred each)
        Assert.True(apc.Health >= 199f, $"APC health {apc.Health:F0}; repairs {sim.Vehicles.RepairSeconds:F1} s; goals {string.Join(", ", world.Agents.Select(a => a.Goal))}");
        Assert.True(world.Stats.VehicleRepairsStarted >= 1 && world.Stats.VehicleRepairTicks > 0);
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// The other side's structure (a mortar battery): some bots (the
    /// saboteurs, a few in a side) go to it, hold interact until the charge is
    /// set, and it goes up when the fuse runs out; not every bot goes.
    /// </summary>
    [Fact]
    public void Saboteurs_set_a_charge_on_the_enemy_structure_and_it_goes_up()
    {
        Simulation sim = Field(96);
        sim.Interacts = Battery(70, 48, team: 1);
        for (int i = 0; i < 8; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 20 + 8 * i), yaw: 0);
        int most = 0;
        World world = Run(sim, 40 * Simulation.TickHz, (_, _, w) => most = Math.Max(most, w.Agents.Count(a => a.Goal == Goal.Charge)));
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        Assert.True(demolition.Charges >= 1, $"charges set {demolition.Charges}; charge jobs {world.Stats.ChargesStarted}, updates at it {world.Stats.ChargeTicks}");
        Assert.True(demolition.Destroyed >= 1, $"destroyed {demolition.Destroyed}, pulled {demolition.Pulled}");
        Assert.InRange(most, 1, 5);
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// Two of the side's structures go down at once, the roadblock (0.3)
    /// nearer the side's engineers than the AA battery (1.0): the one worth
    /// more is mended first all the same (ShooterModule.Structures.cs, 2026-12-03).
    /// </summary>
    [Fact]
    public void Engineers_mend_the_structure_worth_more_first()
    {
        Simulation sim = Field(96);
        sim.Gear = Gear(RepairKits);
        string file = Path.Combine(Path.GetTempPath(), $"bb-armour-two-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "objectives": [],
              "structures": [
                { "id": 3, "name": "Roadblock", "x": 34, "y": 34, "z": 0, "radius": 2.5, "team": 0, "arm_s": 3.5, "fuse_s": 6, "defuse_s": 2.5,
                  "repair_s": 20, "min_repair_s": 10, "strike_m": 15, "value": 0.3 },
                { "id": 4, "name": "AA", "x": 70, "y": 60, "z": 0, "radius": 2.5, "team": 0, "arm_s": 3.5, "fuse_s": 6, "defuse_s": 2.5,
                  "repair_s": 20, "min_repair_s": 10, "strike_m": 15, "value": 1.0 } ] }
            """);
        sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(38 + 2 * i, 20), yaw: MathF.PI / 2);
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        float roadblockAt = float.NaN, aaAt = float.NaN;
        World world = Run(sim, 60 * Simulation.TickHz, (t, s, _) =>
        {
            float now = t / (float)Simulation.TickHz;
            if (t == Simulation.TickHz)
            {
                s.StrikeLanded(new Vector3(34, 34, 0), 6f, team: 1);
                s.StrikeLanded(new Vector3(70, 60, 0), 6f, team: 1);
            }
            if (t > Simulation.TickHz && float.IsNaN(roadblockAt) && demolition.IntegrityOf(3) > 0)
                roadblockAt = now;
            if (t > Simulation.TickHz && float.IsNaN(aaAt) && demolition.IntegrityOf(4) > 0)
                aaAt = now;
        });
        Assert.True(demolition.Destroyed >= 2, $"destroyed {demolition.Destroyed}");
        if (world.Agents.All(a => a.Gear!.Forgot))
            return;
        Assert.False(float.IsNaN(aaAt), $"the AA was never mended; roadblock from {roadblockAt}; goals {string.Join(", ", world.Agents.Select(a => a.Goal))}");
        Assert.True(float.IsNaN(roadblockAt) || aaAt <= roadblockAt, $"AA mending from {aaAt:F1} s, roadblock from {roadblockAt:F1} s");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// A charge set on the side's structure 60 m off: someone sets off to pull
    /// it within about three seconds, not at the next routine look for charge
    /// work (3-6 s: a third of a bunker's 15 s fuse; a playtest, 2026-12-04:
    /// "the defenders suck at disarming bombs").
    /// </summary>
    [Fact]
    public void A_charge_on_its_own_structure_is_answered_at_once()
    {
        // One bot, the charge set at four different moments (four matches): every time it sets off
        // within a beat, never after a routine look 3-6 s later.
        foreach (float armAt in new[] { 8f, 9.3f, 10.6f, 11.9f })
        {
            Simulation sim = Field(96);
            sim.Interacts = Battery(70, 48, team: 0, fuse: 15f);
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 48), yaw: 0);
            SandboxDemolition demolition = sim.Interacts.Demolition!;
            float answeredAt = float.NaN;
            World world = Run(sim, 20 * Simulation.TickHz, (t, s, w) =>
            {
                float now = t / (float)Simulation.TickHz;
                if (t == (int)(armAt * Simulation.TickHz))
                    demolition.Arm(3, team: 1, now: now);
                if (float.IsNaN(answeredAt) && t > armAt * Simulation.TickHz && w.Stats.DefusesStarted > 0)
                    answeredAt = now;
            });
            Assert.False(float.IsNaN(answeredAt), $"armed at {armAt}: nobody went to pull it; goal {world.Agents[0].Goal}");
            Assert.InRange(answeredAt - armAt, 0f, 1.8f);
            Assert.Equal(0, world.Stats.Faults);
        }
    }

    /// <summary>A charge running on its own structure: the owners near it go and pull it before the fuse runs out; destroyed, they repair it.</summary>
    [Fact]
    public void Owners_pull_a_charge_off_their_structure_and_repair_it_once_destroyed()
    {
        Simulation sim = Field();
        sim.Gear = Gear(RepairKits);
        sim.Interacts = Battery(40, 40, team: 0, fuse: 15f);
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(15 + 4 * i, 22), yaw: 0);
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        World world = Run(sim, 60 * Simulation.TickHz, (t, s, _) =>
        {
            if (t == 2 * Simulation.TickHz)
                demolition.Arm(3, team: 1, now: t / (float)Simulation.TickHz); // the enemy's charge, set
            if (t == 25 * Simulation.TickHz && demolition.Destroyed == 0)
                s.StrikeLanded(new Vector3(40, 40, 0), 20f, team: 1); // then a strike brings it down anyway
        });
        Assert.True(demolition.Pulled >= 1, $"pulled {demolition.Pulled}, destroyed {demolition.Destroyed}; pulls set off {world.Stats.DefusesStarted}");
        Assert.True(demolition.Destroyed >= 1, "the strike at 25 s did not destroy it");
        if (world.Agents.All(a => a.Gear!.Forgot))
            return;
        Assert.True(demolition.Repaired >= 1, $"integrity {demolition.IntegrityOf(3):P0}; goals {string.Join(", ", world.Agents.Select(a => a.Goal))}");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// A leader with a strike ready and the other side's structure standing
    /// calls the strike on it, though not in the match's first four minutes,
    /// and it is destroyed; while it is down, its side's strikes are off
    /// (the mortar battery).
    /// </summary>
    [Fact]
    public void A_leader_strikes_the_enemy_structure_and_its_sides_strikes_go_off()
    {
        Simulation sim = Field(96);
        sim.Leaders = new SandboxLeaders(2);
        sim.Interacts = Battery(70, 48, team: 1, fuse: 20f);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 48), yaw: 0);
        ulong leaderSeed = 751;
        while (true)
        {
            Persona p = Persona.Generate(leaderSeed * 1000003UL + 17);
            if (!ShooterModule.IsScout(p) && p.Initiative < 0.1f)
                break;
            leaderSeed++;
        }
        long earlyStrikes = -1;
        World world = Run(sim, 300 * Simulation.TickHz, (t, s, w) =>
        {
            if (t == 0)
                s.Leaders!.Appoint(s, null);
            if (t == 235 * Simulation.TickHz)
                earlyStrikes = w.Stats.StructureStrikes;
        }, seed: leaderSeed, leaders: true);
        Assert.Equal(0, earlyStrikes);
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        Assert.True(demolition.ByStrike >= 1, $"strikes called {sim.Leaders.StrikesCalled}, on structures {world.Stats.StructureStrikes}; destroyed {demolition.Destroyed}");
        Assert.True(world.Stats.StructureStrikes >= 1);
        Assert.True(demolition.StrikesOff(1));
        Assert.False(demolition.StrikesOff(0));
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// A squad on its own with the other side's AA battery standing 60 m off
    /// and nothing else to play: its squad leader marks the battery, and the
    /// squad (scouts or not: a mark is an order) sets a charge on it
    /// (ShooterModule.Structures.cs, 2026-12-03).
    /// </summary>
    [Fact]
    public void A_squad_leader_marks_the_enemy_aa_and_the_squad_blows_it()
    {
        Simulation sim = Field(96);
        sim.Leaders = new SandboxLeaders(2);
        string file = Path.Combine(Path.GetTempPath(), $"bb-armour-aa-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "objectives": [],
              "structures": [ { "id": 5, "name": "AA", "x": 70, "y": 48, "z": 0, "radius": 2.5, "team": 1, "arm_s": 3.5, "fuse_s": 8,
                                "defuse_s": 2.5, "repair_s": 20, "min_repair_s": 10, "strike_m": 15, "value": 1.0 } ] }
            """);
        sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        for (int i = 0; i < 4; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 42 + 4 * i), yaw: 0);
        World world = Run(sim, 60 * Simulation.TickHz, (t, s, _) =>
        {
            if (t == 0)
                s.Leaders!.Appoint(s, null);
        }, leaders: true);
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        Assert.True(world.Stats.StructureMarks >= 1, $"marks {world.Stats.StructureMarks}; orders {world.Stats.BotOrders}");
        Assert.True(demolition.Destroyed >= 1, $"destroyed {demolition.Destroyed}; charges {demolition.Charges}, charge jobs {world.Stats.ChargesStarted}; heeded {world.Stats.OrdersHeeded} ignored {world.Stats.OrdersIgnored}; goals {string.Join(", ", world.Agents.Select(a => a.Goal + "/" + a.Social.Rank))}");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// A structure of theirs broken far off (about 240 m, as a side's spawns
    /// stand 120-200 m and more from its mortar battery), with an
    /// objective to play nearer: the engineers still go and repair it, the
    /// pull growing the longer it stays down. Until 2026-12-02 nothing past
    /// 200 m was considered, and a battery blown in the other side's ground
    /// stayed down for 45 minutes of a live match.
    /// </summary>
    [Fact]
    public void Engineers_go_far_for_a_structure_left_down()
    {
        SandboxGear gear = Gear("""
            { "regen": false,
              "items": [ { "id": 14, "class": "repair_tool", "use": "structure", "effects": ["repair"], "cooldown_s": 0.5, "reach_m": 2 } ],
              "loadouts": [ { "label": "engineer", "items": [1, 14] } ],
              "structures": [ { "id": 900, "x": 20, "y": 20, "z": 0, "team": 0, "radius": 2.5, "repair_s": 8, "min_repair_s": 4, "break_at": [1] } ] }
            """);
        // A 500 m field: its zones (x 250, y 110 / 250 / 390) are all over 200 m from the structure,
        // and the engineers start by the nearest zone, about 240 m from it.
        Simulation sim = new(MapGenerator.Generate(5, 500, buildings: false), 5) { Gear = gear };
        for (int i = 0; i < 4; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(236 + 4 * i, 112), yaw: 0);
        float setOff = -1;
        World world = Run(sim, 200 * Simulation.TickHz, (t, _, w) =>
        {
            if (setOff < 0 && w.Stats.RepairsStarted > 0)
                setOff = t / (float)Simulation.TickHz;
        });
        SandboxGear.StructureState structure = gear.Structures[0];
        if (world.Agents.All(a => a.Gear!.Forgot))
            return;
        // Set off from where they stand, not after wandering within reach by chance.
        Assert.InRange(setOff, 1f, 45f);
        Assert.True(structure.Repairs >= 1, $"integrity {structure.Integrity:P0}, worked on {structure.RepairSeconds:F1} s; repairs set off {world.Stats.RepairsStarted}; goals {string.Join(", ", world.Agents.Select(a => a.Goal))}");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// Squad lanes (ShooterModule.Lanes.cs, 2026-12-04): two enemy AA batteries, one
    /// 22 m from the squad in another squad's area, one 68 m off in its own.
    /// Its leader marks its own lane's, and the squad blows that one, not the
    /// near one. A player, live: squad leaders "pick objectives for our squad
    /// that is not in our lane".
    /// </summary>
    [Fact]
    public void A_squad_leader_marks_in_its_own_lane_not_the_nearer_one()
    {
        Simulation sim = Field(96);
        sim.Leaders = new SandboxLeaders(2);
        string file = Path.Combine(Path.GetTempPath(), $"bb-armour-lane-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "objectives": [],
              "structures": [ { "id": 5, "name": "AA near", "x": 34, "y": 48, "z": 0, "radius": 2.5, "team": 1, "arm_s": 3.5, "fuse_s": 8,
                                "defuse_s": 2.5, "repair_s": 20, "min_repair_s": 10, "value": 1.0, "squads": [1] },
                              { "id": 6, "name": "AA own", "x": 80, "y": 48, "z": 0, "radius": 2.5, "team": 1, "arm_s": 3.5, "fuse_s": 8,
                                "defuse_s": 2.5, "repair_s": 20, "min_repair_s": 10, "value": 1.0, "squads": [0] } ] }
            """);
        sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        for (int i = 0; i < 4; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 42 + 4 * i), yaw: 0);
        World world = Run(sim, 60 * Simulation.TickHz, (t, s, _) =>
        {
            if (t == 0)
                s.Leaders!.Appoint(s, null);
        }, leaders: true);
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        Assert.True(world.Stats.StructureMarks >= 1, $"marks {world.Stats.StructureMarks}; orders {world.Stats.BotOrders}");
        Assert.True(demolition.ChargesOn(6) >= 1, $"charges on its own lane's {demolition.ChargesOn(6)}, on the near one {demolition.ChargesOn(5)}");
        Assert.True(demolition.ChargesOn(5) < demolition.ChargesOn(6), $"charges on its own lane's {demolition.ChargesOn(6)}, on the near one {demolition.ChargesOn(5)}");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// Squad lanes for members (ShooterModule.Lanes.cs): two objectives to take, one
    /// 35 m off in another squad's area, one 74 m off (the other way) in this
    /// squad's. Most of the squad goes to its own.
    /// </summary>
    [Fact]
    public void A_squad_works_its_own_lanes_objective_first()
    {
        int near = 0, own = 0;
        for (ulong seed = 1; seed <= 3; seed++)
        {
            Simulation sim = Field(96, seed);
            sim.Leaders = new SandboxLeaders(2);
            string file = Path.Combine(Path.GetTempPath(), $"bb-lane-obj-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
            File.WriteAllText(file, """
                { "objectives": [ { "id": 0, "name": "near", "x": 26, "y": 80, "z": 0, "owner": 1, "work": 3.5, "hold": 600, "undo": 2.5, "squads": [1] },
                                  { "id": 1, "name": "own", "x": 80, "y": 20, "z": 0, "owner": 1, "work": 3.5, "hold": 600, "undo": 2.5, "squads": [0] } ] }
                """);
            sim.Interacts = new InteractObjectives(file);
            File.Delete(file);
            for (int i = 0; i < 6; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12, 38 + 4 * i), yaw: 0);
            World world = Run(sim, 50 * Simulation.TickHz, (t, s, w) =>
            {
                if (t == 0)
                    s.Leaders!.Appoint(s, null);
                // Squad players only: a lone wolf plays for itself, lanes or not.
                // Stop accumulating once team 0 captures its own lane's objective (id 1).
                if (t >= 25 * Simulation.TickHz && t % Simulation.TickHz == 0 && !s.Interacts!.Holds(1, 0))
                    foreach (SimPlayer p in s.Players)
                        if (p.Alive && w.Agents.FirstOrDefault(a => a.Slot == p.Slot) is { Social.LoneWolf: false })
                        {
                            if (Vector2.Distance(p.Position, new Vector2(26, 80)) < 15)
                                near++;
                            if (Vector2.Distance(p.Position, new Vector2(80, 20)) < 15)
                                own++;
                        }
            }, seed: seed, leaders: true);
            Assert.Equal(0, world.Stats.Faults);
        }
        Assert.True(own > 0 && own > 2.5 * near, $"squad players' seconds by its own lane's objective {own}, by the near one {near}");
    }

    /// <summary>
    /// A repair the body never takes (live 2026-12-05: a bunker's gun out
    /// of reach): its structure gains nothing however long the kit is held. The
    /// engineers give it up after a few seconds of nothing instead of standing
    /// at it for the rest of the match.
    /// </summary>
    [Fact]
    public void A_repair_that_makes_no_progress_is_given_up()
    {
        SandboxGear gear = Gear("""
            { "regen": false,
              "items": [ { "id": 14, "class": "repair_tool", "use": "structure", "effects": ["repair"], "cooldown_s": 0.5, "reach_m": 2 } ],
              "loadouts": [ { "label": "engineer", "items": [1, 14] } ],
              "structures": [ { "id": 900, "x": 30, "y": 30, "z": 0, "team": 0, "radius": 2.5, "repair_s": 100000000, "min_repair_s": 100000000, "break_at": [1] } ] }
            """);
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = gear };
        for (int i = 0; i < 4; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(24 + 3 * i, 24), yaw: 0);
        World world = Run(sim, 60 * Simulation.TickHz);
        if (world.Agents.All(a => a.Gear!.Forgot))
            return;
        Assert.True(world.Stats.RepairsStarted >= 1, $"repairs set off {world.Stats.RepairsStarted}");
        Assert.True(world.Stats.RepairsStalled >= 1, $"given up {world.Stats.RepairsStalled}; repair updates {world.Stats.RepairTicks}");
        // Nobody stands at it for most of the minute.
        Assert.True(world.Stats.RepairTicks < 4 * 30 * Simulation.TickHz, $"repair updates {world.Stats.RepairTicks}");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// The front line (ShooterModule.Front.cs, 2026-12-05): a side defending an objective
    /// at its rear with a bunker out front. Most of its defenders hold the bunker,
    /// not the objective (live on Panama: the defence "sat with the
    /// hands in pocket in the back by the target cars").
    /// </summary>
    [Fact]
    public void Defenders_hold_the_front_structure_not_only_the_objective()
    {
        Simulation sim = Field(96);
        string file = Path.Combine(Path.GetTempPath(), $"bb-front-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "objectives": [ { "id": 0, "name": "rear", "x": 86, "y": 48, "z": 0, "owner": 1, "work": 3.5, "hold": 600, "undo": 2.5 } ],
              "structures": [ { "id": 5, "name": "bunker", "x": 40, "y": 48, "z": 0, "radius": 2.5, "team": 1, "arm_s": 3.5, "fuse_s": 15,
                                "defuse_s": 2.5, "repair_s": 30, "min_repair_s": 10, "value": 0.9 } ] }
            """);
        sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        for (int i = 0; i < 10; i++)
            sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(84, 36 + 2.5f * i), yaw: MathF.PI);
        int front = 0, rear = 0;
        World world = Run(sim, 45 * Simulation.TickHz, (t, s, w) =>
        {
            if (t >= 30 * Simulation.TickHz && t % Simulation.TickHz == 0)
                foreach (SimPlayer p in s.Players)
                    if (p.Alive)
                    {
                        if (Vector2.Distance(p.Position, new Vector2(40, 48)) < 16)
                            front++;
                        if (Vector2.Distance(p.Position, new Vector2(86, 48)) < 12)
                            rear++;
                    }
        });
        Assert.True(front > rear, $"bot-seconds at the bunker {front}, at the objective {rear}; holds picked {world.Stats.HoldPicks}, updates holding {world.Stats.GuardTicks}");
        Assert.True(world.Stats.GuardTicks > 0);
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// Attackers standing near an enemy fortification/bunker within opportunistic range
    /// arm charges without requiring the scout roll or a leader mark.
    /// </summary>
    [Fact]
    public void Non_scout_attacker_near_enemy_structure_arms_charge()
    {
        ulong nonScoutSeed = 1;
        while (true)
        {
            if (Enumerable.Range(0, 4).All(s => !ShooterModule.IsScout(Persona.Generate(nonScoutSeed * 1000003UL + (ulong)s * 7919UL + 17))))
                break;
            nonScoutSeed++;
        }

        Simulation sim = Field(120);
        string file = Path.Combine(Path.GetTempPath(), $"bb-opp-charge-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "objectives": [ { "id": 10, "name": "far", "x": 100, "y": 60, "z": 0, "owner": 1, "work": 3.5, "hold": 600, "undo": 2.5 } ],
              "structures": [ { "id": 3, "name": "bunker", "x": 38, "y": 60, "z": 0, "radius": 6, "team": 1,
                                "arm_s": 3.5, "fuse_s": 5, "defuse_s": 2.5, "repair_s": 20, "min_repair_s": 10, "value": 0.4 } ] }
            """);
        sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        for (int i = 0; i < 4; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(22, 54 + 4 * i), yaw: 0);

        World world = Run(sim, 30 * Simulation.TickHz, seed: nonScoutSeed);
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        Assert.All(world.Agents, a => Assert.False(ShooterModule.IsScout(a)));
        Assert.True(demolition.Charges >= 1, $"charges {demolition.Charges}, started {world.Stats.ChargesStarted}, chargeTicks {world.Stats.ChargeTicks}");
        Assert.True(demolition.Destroyed >= 1, $"destroyed {demolition.Destroyed}");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// An APC whose advance is blocked against an enemy roadblock dismounts crew to plant charges on it.
    /// </summary>
    [Fact]
    public void Stalled_apc_near_enemy_roadblock_dismounts_and_plants_charge()
    {
        Simulation sim = Field(160);
        string objFile = Path.Combine(Path.GetTempPath(), $"bb-apc-block-obj-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(objFile, """
            { "objectives": [ { "id": 10, "name": "goal", "x": 135, "y": 80, "z": 0, "owner": 1, "work": 3.5, "hold": 600, "undo": 2.5 } ],
              "structures": [ { "id": 84, "name": "Roadblock", "x": 58, "y": 80, "z": 0, "radius": 6, "team": 1,
                                "arm_s": 3.5, "fuse_s": 5, "defuse_s": 2.5, "repair_s": 20, "min_repair_s": 10, "value": 0.4 } ] }
            """);
        sim.Interacts = new InteractObjectives(objFile);
        File.Delete(objFile);

        string vehFile = Path.Combine(Path.GetTempPath(), $"bb-apc-block-veh-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(vehFile, """
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive" }, { "role": "gunner", "mode": "turret", "gun": 0 }, { "role": "passenger", "mode": "ride", "count": 4 } ],
                "guns": [ { "items": [200], "yaw_deg": null, "pitch_deg": [-11.5, 57.3], "shots_to_overheat": 12, "cool_s": 2, "overheat_s": 5 } ],
                "drive": { "top_speed_ms": 15, "reverse_speed_ms": 5, "accel_ms2": 3, "brake_ms2": 6, "turn_radius_m": 8, "max_yaw_deg_s": 50, "length_m": 6.3, "width_m": 3 } } ],
              "items": [ { "id": 200, "class": "lmg", "fire": "auto", "mag": 250, "rounds_per_s": 2.22, "range_m": [0, 300], "targets": ["person", "vehicle"] } ],
              "guns_sim": { "200": { "damage": 125, "vehicle_damage": 114, "refire_s": 0.45, "cone_min": 0.3, "cone_max": 1.0, "per_shot": 0.01, "recover": 4 } },
              "armor_sim": { "0": { "rating": 65, "prevention": 1, "coverage": [0.95, 0.95, 0.95, 0.95] } },
              "placed": [ { "class": 0, "team": 0, "x": 48, "y": 80, "yaw_deg": 0, "eye_m": 2.6 } ] }
            """);
        sim.Vehicles = new SandboxVehicles(vehFile, sim.Map, sim.Interacts.Infos().ToList());
        File.Delete(vehFile);

        SimPlayer driver = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(46, 80), yaw: 0);
        SimPlayer rider = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(46, 83), yaw: 0);
        SandboxVehicles.Put(driver, sim.Vehicles.All[0], 0);
        SandboxVehicles.Put(rider, sim.Vehicles.All[0], 2);

        SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
        SandboxDemolition demolition = sim.Interacts.Demolition!;
        World world = Run(sim, 40 * Simulation.TickHz, (_, _, _) =>
        {
            if (demolition.IntegrityOf(84) >= 1f && (apc.Position.X >= 49f || Vector2.Distance(new Vector2(apc.Position.X, apc.Position.Y), new Vector2(49, 80)) > 1f))
            {
                apc.Position.X = 49f;
                apc.Position.Y = 80f;
                if (apc.Motion is not null)
                {
                    apc.Motion.Position.X = 49f;
                    apc.Motion.Position.Y = 80f;
                    apc.Motion.Speed = 0f;
                }
            }
        });
        Assert.True(demolition.Charges >= 1, $"charges {demolition.Charges}, started {world.Stats.ChargesStarted}, chargeTicks {world.Stats.ChargeTicks}");
        Assert.Equal(0, world.Stats.Faults);
    }
}
