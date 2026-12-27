using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Mounted guns and seats (VehicleRacingModule.Guns.cs, SandboxVehicles.cs), brain and sandbox together on an open field.</summary>
public sealed class GunTests
{
    /// <summary>A bunker of the reference game's shape: one gun all the way round, four passenger seats; the minigun's numbers [data].</summary>
    private static SandboxVehicles Bunker(Simulation sim, float x, float y, byte team, float yawDeg = 180, string yawArc = "null", float spawnShare = 0,
        int shotsToOverheat = 80, float damage = 30, string doors = "")
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-guns-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, $$"""
            { "vehicles": [ { "id": 0, "class": "emplacement", "moves": false, "health": 175, "reach_m": 8, {{(doors.Length > 0 ? $"\"doors\": {doors}, \"door_reach_m\": 2," : "")}}
                "seats": [ { "role": "gunner", "mode": "turret", "gun": 0 }, { "role": "passenger", "mode": "ride", "count": 4 } ],
                "guns": [ { "items": [200], "yaw_deg": {{yawArc}}, "pitch_deg": [-27, 41], "shots_to_overheat": {{shotsToOverheat}}, "cool_s": 2, "overheat_s": 5 } ] } ],
              "items": [ { "id": 200, "class": "lmg", "fire": "auto", "mag": 250, "rounds_per_s": 15, "range_m": [0, 300] } ],
              "guns_sim": { "200": { "damage": {{damage}}, "refire_s": 0.065, "cone_min": 0.5, "cone_max": 1.0, "per_shot": 0.12, "recover": 4 } },
              "placed": [ { "class": 0, "team": {{team}}, "x": {{x}}, "y": {{y}}, "yaw_deg": {{yawDeg}}, "eye_m": 2.5, "spawn_share": {{spawnShare}} } ] }
            """);
        SandboxVehicles vehicles = new(file, sim.Map);
        File.Delete(file);
        return vehicles;
    }

    private static Simulation Field(ulong seed = 5) => new(MapGenerator.Generate(5, 64, buildings: false), seed);

    private static GoalsMessage Defended(float x, float y) => new()
    {
        Goals = [new InteractTargetGoal { Id = 0, X = x, Y = y, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] }],
    };

    private static World Run(Simulation sim, int ticks, Action<Simulation, World>? eachTick = null, GoalsMessage? objectives = null, ulong seed = 1)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(objectives ?? new GoalsMessage());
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
            eachTick?.Invoke(sim, world);
        }
        return world;
    }

    /// <summary>A bot put straight into the gun seat, as the body puts a person who took it.</summary>
    private static SimPlayer Gunner(Simulation sim, SandboxVehicles vehicles, byte team)
    {
        SimPlayer gunner = sim.AddPlayer(PlayerKind.Bot, team, new Vector2(vehicles.All[0].Position.X + 3, vehicles.All[0].Position.Y), yaw: MathF.PI);
        SandboxVehicles.Put(gunner, vehicles.All[0], 0);
        return gunner;
    }

    /// <summary>
    /// A bot at a bunker's gun: no feet (it stays at the gun), the gun's own
    /// pitch arc, and enemies in front of it killed from the gun, by the
    /// gun's numbers. The gun never runs dry (the reference game's turret weapons are
    /// infinite_ammo [data]); only heat stops it.
    /// </summary>
    [Fact]
    public void A_gunner_at_a_bunker_stays_on_the_gun_and_kills_what_comes_into_its_arc()
    {
        Simulation sim = Field();
        sim.Vehicles = Bunker(sim, 40, 32, team: 1);
        SimPlayer gunner = Gunner(sim, sim.Vehicles, 1);
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(16, 26 + 6 * i), yaw: 0);
        float lowest = float.MaxValue, highest = float.MinValue;
        World world = Run(sim, 20 * Simulation.TickHz, (s, w) =>
        {
            Assert.Same(s.Vehicles!.All[0], gunner.Vehicle);
            lowest = MathF.Min(lowest, gunner.Pitch);
            highest = MathF.Max(highest, gunner.Pitch);
        });
        Assert.True(sim.Vehicles.GunKills >= 2, $"kills from the gun: {sim.Vehicles.GunKills} ({sim.Vehicles.GunShots} shots, {sim.Vehicles.GunHits} hits)");
        Assert.True(world.Stats.GunKills >= 2, $"the brain counted {world.Stats.GunKills} kills from guns");
        Assert.InRange(lowest, -27f * MathF.PI / 180f - 1e-3f, 41f * MathF.PI / 180f);
        Assert.InRange(highest, -27f * MathF.PI / 180f, 41f * MathF.PI / 180f + 1e-3f);
        Assert.Equal(new Vector2(40, 32), gunner.Position);
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// Heat, by the player: with targets in front all the while (tough ones,
    /// and a gun that heats quickly, so the fire goes on), a rookie
    /// holds the trigger into the lockout again and again; a careful
    /// gunner stops short of it and lets the gun cool.
    /// </summary>
    [Fact]
    public void A_rookie_runs_the_gun_into_its_lockout_and_a_careful_gunner_lets_it_cool()
    {
        static ulong SeedWhere(Func<Persona, bool> want)
        {
            for (ulong seed = 1; seed < 40000; seed++)
                if (want(Persona.Generate(seed * 1000003UL + 17)))
                    return seed;
            throw new Xunit.Sdk.XunitException("no persona seed matched");
        }
        string Shots = "";
        (int Overheats, float Fire) Play(ulong seed)
        {
            Simulation sim = Field();
            sim.Vehicles = Bunker(sim, 40, 32, team: 1, shotsToOverheat: 30, damage: 4);
            Gunner(sim, sim.Vehicles, 1);
            for (int i = 0; i < 4; i++)
                sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(29 + i, 26 + 4 * i), yaw: 0);
            World world = Run(sim, 40 * Simulation.TickHz, seed: seed);
            Shots = $"{sim.Vehicles.GunShots} shots, {sim.Vehicles.GunHits} hits, {sim.Vehicles.GunKills} kills, {world.Stats.GunFightSeconds:F1} s fighting, gunner seconds {sim.Vehicles.GunnerSeconds:F0}";
            return (sim.Vehicles.Overheats, (float)world.Stats.GunFireSeconds);
        }
        ulong rookie = SeedWhere(p => p.Savvy < 0.2f && p.BurstDiscipline < 0.4f);
        ulong careful = SeedWhere(p => p.Savvy >= 0.5f && p.BurstDiscipline > 0.75f);
        (int rookieHot, float rookieFire) = Play(rookie);
        (int carefulHot, float carefulFire) = Play(careful);
        Assert.True(rookieHot >= 1, $"rookie: {rookieHot} lockouts in {rookieFire:F1} s of fire; {Shots} shots");
        Assert.True(carefulHot < rookieHot, $"careful {carefulHot} lockouts ({carefulFire:F1} s of fire) against the rookie's {rookieHot} ({rookieFire:F1} s)");
        Assert.True(carefulFire > 3f, $"the careful gunner still fights: {carefulFire:F1} s of fire");
    }

    /// <summary>
    /// The arc: an enemy right under the gun, below its lowest pitch, cannot
    /// be shot from it, and the gunner gets off to fight on foot.
    /// </summary>
    [Fact]
    public void An_enemy_under_the_guns_arc_makes_the_gunner_get_off()
    {
        Simulation sim = Field();
        sim.Vehicles = Bunker(sim, 40, 32, team: 1);
        SimPlayer gunner = Gunner(sim, sim.Vehicles, 1);
        sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(38.2f, 32), yaw: 0);
        double offAt = -1;
        World world = Run(sim, 10 * Simulation.TickHz, (s, w) =>
        {
            if (offAt < 0 && gunner.Vehicle is null)
                offAt = s.Tick / (double)Simulation.TickHz;
        });
        Assert.True(offAt is > 0 and < 6, $"got off at {offAt:F1} s");
        Assert.Equal(1, world.Stats.GunLeaves[(int)GunLeave.Flanked]);
    }

    /// <summary>
    /// A person's APC: an enemy close beside it, under the gun's lowest
    /// pitch, does not make the gunner jump off (the driver gets it clear;
    /// a bot that got off would be left behind).
    /// </summary>
    [Fact]
    public void A_gunner_stays_on_a_vehicle_a_person_drives_with_an_enemy_under_the_gun()
    {
        Simulation sim = Field();
        sim.Vehicles = Apc(sim);
        SimPlayer driver = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(42, 32), yaw: 0);
        SandboxVehicles.Put(driver, sim.Vehicles.All[0], 0);
        SimPlayer gunner = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(43, 32), yaw: MathF.PI);
        SandboxVehicles.Put(gunner, sim.Vehicles.All[0], 1);
        sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(38.2f, 32), yaw: 0);
        World world = Run(sim, 10 * Simulation.TickHz);
        Assert.Same(sim.Vehicles.All[0], gunner.Vehicle);
        Assert.Equal(0, world.Stats.GunLeaves[(int)GunLeave.Flanked]);
    }

    /// <summary>
    /// Enemies off to the gun's side, first glimpsed at the edge of view:
    /// once the gun has swung round to them they are made out as quickly as
    /// if they had been in front all along, and shot.
    /// </summary>
    [Fact]
    public void A_gunner_makes_out_enemies_that_come_in_from_the_side_and_kills_them()
    {
        int kills = 0;
        for (ulong seed = 1; seed <= 5; seed++)
        {
            Simulation sim = Field(seed);
            sim.Vehicles = Bunker(sim, 40, 32, team: 1);
            Gunner(sim, sim.Vehicles, 1);
            for (int i = 0; i < 3; i++)
                sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(34 + 6 * i, 6), yaw: 0);
            Run(sim, 25 * Simulation.TickHz, seed: seed);
            kills += sim.Vehicles.GunKills;
        }
        Assert.True(kills >= 5, $"{kills} kills from the gun over five matches");
    }

    /// <summary>
    /// The trigger at a gun: against tough enemies about 38 m off, a gunner
    /// holds the trigger for most of the fight (no magazine to save: bursts
    /// the heat ends, not a rifleman's taps), and a careful one stops short of
    /// the lockout, as people lit the gun up without overheating it.
    /// </summary>
    [Fact]
    public void A_gunner_lights_the_gun_up_for_most_of_a_fight_without_locking_it()
    {
        static ulong SeedWhere(Func<Persona, bool> want)
        {
            for (ulong seed = 1; seed < 40000; seed++)
                if (want(Persona.Generate(seed * 1000003UL + 17)))
                    return seed;
            throw new Xunit.Sdk.XunitException("no persona seed matched");
        }
        ulong careful = SeedWhere(p => p.Savvy >= 0.5f && p.BurstDiscipline > 0.6f);
        Simulation sim = Field();
        sim.Vehicles = Apc(sim, damage: 2);
        SimPlayer driver = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(42, 32), yaw: 0);
        SandboxVehicles.Put(driver, sim.Vehicles.All[0], 0);
        SimPlayer gunner = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(43, 32), yaw: MathF.PI);
        SandboxVehicles.Put(gunner, sim.Vehicles.All[0], 1);
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(2 + 2 * i, 26 + 6 * i), yaw: 0);
        World world = Run(sim, 30 * Simulation.TickHz, seed: careful);
        double fight = world.Stats.GunFightSeconds, fire = world.Stats.GunFireSeconds;
        string what = $"fire {fire:F1} s of {fight:F1} s fighting, {sim.Vehicles.GunShots} shots, {sim.Vehicles.GunHits} hits, {sim.Vehicles.Overheats} lockouts";
        Assert.True(fight > 10, what);
        Assert.True(fire > 0.5 * fight, what);
        Assert.Equal(0, sim.Vehicles.Overheats);
    }

    /// <summary>
    /// A gun swung from one enemy to the next settles on them, not far past:
    /// while the trigger is held the gun points within a few degrees of an
    /// enemy, with no rifleman's flick through the gun's steep curve.
    /// </summary>
    [Fact]
    public void A_gun_swung_onto_the_next_enemy_settles_on_it_and_fires_only_near_it()
    {
        List<float> errors = [];
        for (ulong seed = 1; seed <= 3; seed++)
        {
            Simulation sim = Field(seed);
            sim.Vehicles = Apc(sim, damage: 2);
            SimPlayer driver = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(42, 32), yaw: 0);
            SandboxVehicles.Put(driver, sim.Vehicles.All[0], 0);
            SimPlayer gunner = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(43, 32), yaw: MathF.PI);
            SandboxVehicles.Put(gunner, sim.Vehicles.All[0], 1);
            // Spread round the gun, so it swings from one to the next.
            foreach (Vector2 at in new[] { new Vector2(10, 32), new Vector2(40, 4), new Vector2(18, 54), new Vector2(14, 10) })
                sim.AddPlayer(PlayerKind.Dummy, 0, at, yaw: 0);
            Run(sim, 25 * Simulation.TickHz, (s, w) =>
            {
                if ((gunner.Held & Simulation.BitFire) == 0)
                    return;
                float best = float.MaxValue;
                foreach (SimPlayer p in s.Players)
                {
                    if (p.Team == gunner.Team || !p.Alive)
                        continue;
                    float bearing = MathF.Atan2(p.Position.Y - gunner.Position.Y, p.Position.X - gunner.Position.X);
                    best = MathF.Min(best, MathF.Abs(MathF.IEEERemainder(bearing - gunner.Yaw, 2 * MathF.PI)));
                }
                if (best < float.MaxValue)
                    errors.Add(best * 180f / MathF.PI);
            }, seed: seed);
        }
        errors.Sort();
        float p90 = errors[(int)(errors.Count * 0.9)];
        string what = $"{errors.Count} firing ticks; off the nearest enemy p50 {errors[errors.Count / 2]:F1}°, p90 {p90:F1}°, max {errors[^1]:F1}°";
        Assert.True(errors.Count > 200, what);
        Assert.True(p90 < 4f, what);
    }

    /// <summary>
    /// A shielded gun seat (the reference game's APC: the gunner is inside the armour): an
    /// enemy bot in plain view of the gun neither sees nor hurts the gunner,
    /// while the gunner fights it.
    /// </summary>
    [Fact]
    public void A_gunner_in_a_shielded_seat_is_out_of_the_enemys_sight_and_fire()
    {
        Simulation sim = Field();
        sim.Vehicles = Apc(sim, damage: 2, shielded: true);
        SimPlayer driver = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(42, 32), yaw: 0);
        SandboxVehicles.Put(driver, sim.Vehicles.All[0], 0);
        SimPlayer gunner = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(43, 32), yaw: MathF.PI);
        SandboxVehicles.Put(gunner, sim.Vehicles.All[0], 1);
        SimPlayer enemy = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0);
        float lowest = gunner.Health;
        World world = Run(sim, 15 * Simulation.TickHz, (s, w) => lowest = MathF.Min(lowest, gunner.Health));
        Assert.True(gunner.Alive && lowest == gunner.Health, $"gunner health fell to {lowest}");
        Assert.True(sim.Vehicles.GunShots > 0, "the gunner never fired");
        Assert.Equal(0, world.Stats.Faults);
    }

    private static SandboxVehicles Apc(Simulation sim, float damage = 30, bool shielded = false)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-apc-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, $$"""
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive", "shielded": {{(shielded ? "true" : "false")}} },
                           { "role": "gunner", "mode": "turret", "gun": 0, "shielded": {{(shielded ? "true" : "false")}} },
                           { "role": "passenger", "mode": "ride", "count": 4 } ],
                "guns": [ { "items": [200], "pitch_deg": [-11, 57], "shots_to_overheat": 12, "cool_s": 2, "overheat_s": 5 } ] } ],
              "items": [ { "id": 200, "class": "lmg", "fire": "auto", "mag": 250, "rounds_per_s": 2.5, "range_m": [0, 300] } ],
              "guns_sim": { "200": { "damage": {{damage}}, "refire_s": 0.4, "cone_min": 0.3, "cone_max": 1.0, "per_shot": 0.01, "recover": 4 } },
              "placed": [ { "class": 0, "team": 1, "x": 40, "y": 32, "yaw_deg": 180, "eye_m": 2.6 } ] }
            """);
        SandboxVehicles vehicles = new(file, sim.Map);
        File.Delete(file);
        return vehicles;
    }

    /// <summary>
    /// A useless gun: nothing to shoot at or hear, and the gunner gets off
    /// after a while of its own (longer for campers and gun-lovers), not at
    /// once; then it does not take that gun straight back.
    /// </summary>
    [Fact]
    public void A_gunner_with_nothing_to_shoot_gets_off_after_a_while_and_stays_off()
    {
        Simulation sim = Field();
        sim.Vehicles = Bunker(sim, 40, 32, team: 1);
        SimPlayer gunner = Gunner(sim, sim.Vehicles, 1);
        double offAt = -1;
        World world = Run(sim, 120 * Simulation.TickHz, (s, w) =>
        {
            if (offAt < 0 && gunner.Vehicle is null)
                offAt = s.Tick / (double)Simulation.TickHz;
        });
        Assert.True(offAt is >= 19 and <= 90, $"got off at {offAt:F1} s");
        Assert.Null(gunner.Vehicle);
        Assert.Equal(1, world.Stats.GunLeaves[(int)GunLeave.Quiet]);
        Assert.Equal(1, world.Stats.GunnerSeats);
    }

    /// <summary>
    /// 2026-12-22: a fixed gun that guards nothing (every objective nobody's at first, and far off) is left although
    /// the side fights within its reach where it cannot be brought to bear: behind the gun, here. The same gun of a
    /// side with something of its own to defend is kept, and so is it with the rule off.
    /// </summary>
    [Theory]
    [InlineData(255, true, false)]
    [InlineData(1, true, true)]
    [InlineData(255, false, true)]
    public void A_gun_that_guards_nothing_is_left_when_the_fight_is_elsewhere(int owner, bool rule, bool stays)
    {
        int stayed = 0;
        for (ulong seed = 1; seed <= 4; seed++)
        {
            Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 5);
            sim.Vehicles = Bunker(sim, 60, 128, team: 1, yawDeg: 180, yawArc: "[-60, 60]"); // faces away from the fight
            SimPlayer gunner = Gunner(sim, sim.Vehicles, 1);
            SimPlayer foe = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(150, 128), yaw: 0);
            TuningProfile tuning = new();
            tuning.Individuality.Guns.Enabled = rule;
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetGoals(new GoalsMessage
            {
                Goals = [new InteractTargetGoal { Id = 0, X = 230, Y = 128, Z = 0, Radius = 2.5f, OwnerTeam = (byte)owner, Progress = 1, Requires = [] }],
            });
            ObserveFrame observe = new();
            ActFrame act = new();
            bool off = false;
            for (int t = 0; t < 110 * Simulation.TickHz; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                world.Shooter.AddContact(1, foe.Position); // its side meets the enemy there all the while
                world.Tick(observe, act);
                sim.ApplyAct(act);
                off |= gunner.Vehicle is null;
            }
            stayed += off ? 0 : 1;
            Assert.Equal(0, world.Stats.Faults);
        }
        Assert.Equal(stays ? 4 : 0, stayed);
    }

    /// <summary>
    /// 2026-12-22: a structure is an idle post, hardly worth a charge, a repair or a strike, only when a fixed gun
    /// stands on it, no objective is near it, and its side has no objective of its own.
    /// </summary>
    [Theory]
    [InlineData(255, 230, true, true, true)]
    [InlineData(1, 230, true, true, false)] // its side has something to defend: the bunker is its line
    [InlineData(255, 120, true, true, false)] // by an objective
    [InlineData(255, 230, false, true, false)] // no gun on it: it has some use of its own
    [InlineData(255, 230, true, false, false)] // the rule off
    public void A_bunker_is_an_idle_post_only_when_it_guards_nothing(int owner, float siteX, bool gun, bool rule, bool idle)
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 5);
        sim.Vehicles = Bunker(sim, gun ? 60 : 200, 128, team: 1);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(200, 60), yaw: 0);
        TuningProfile tuning = new();
        tuning.Individuality.Guns.Enabled = rule;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(new GoalsMessage
        {
            Goals =
            [
                new InteractTargetGoal { Id = 0, X = siteX, Y = 128, Z = 0, Radius = 2.5f, OwnerTeam = (byte)owner, Progress = 1, Requires = [] },
                new InteractTargetGoal { Id = 7, Tool = "repair", X = 60, Y = 128, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Value = 0.9f },
            ],
        });
        ObserveFrame observe = new();
        ActFrame act = new();
        sim.Step();
        sim.FillObserve(observe);
        world.Tick(observe, act);
        Assert.Equal(idle, world.Vehicles.IdlePostById(7));
    }

    /// <summary>
    /// About to go: a bunker hit again and again, its health running down,
    /// is left by its gunner before it is destroyed with the gunner in it.
    /// </summary>
    [Fact]
    public void A_gunner_gets_off_a_bunker_that_is_about_to_be_destroyed()
    {
        for (ulong seed = 1; seed <= 4; seed++)
        {
            Simulation sim = Field(seed);
            sim.Vehicles = Bunker(sim, 40, 32, team: 1);
            SimPlayer gunner = Gunner(sim, sim.Vehicles, 1);
            SimPlayer rocketeer = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(5, 5), yaw: 0);
            World world = Run(sim, 12 * Simulation.TickHz, (s, w) =>
            {
                if (s.Tick % Simulation.TickHz == 0 && s.Tick >= 3 * Simulation.TickHz)
                    s.HurtVehicle(s.Vehicles!.All[0], 25, rocketeer);
            }, seed: seed);
            Assert.True(gunner.Alive && gunner.Vehicle is null, $"seed {seed}: gunner alive {gunner.Alive}, seated {gunner.Vehicle is not null}, bunker health {sim.Vehicles.All[0].Health}");
            Assert.Equal(1, world.Stats.GunLeaves[(int)GunLeave.Losing]);
        }
    }

    /// <summary>
    /// Spawned into a bunker's passenger seat (the reference game puts a player who spawns
    /// at a bunker in its last free seat): each rider either takes the free
    /// gun or gets out within a few seconds; nobody sits on in a bunker
    /// going nowhere. Over a few matches some take the gun.
    /// </summary>
    [Fact]
    public void Riders_spawned_into_a_bunker_take_its_gun_or_get_out()
    {
        int gunners = 0, out_ = 0;
        for (ulong seed = 1; seed <= 5; seed++)
        {
            Simulation sim = Field(seed);
            sim.Vehicles = Bunker(sim, 40, 32, team: 1, spawnShare: 1);
            for (int i = 0; i < 4; i++)
                sim.AddPlayer(PlayerKind.Bot, 1);
            Assert.Equal(4, sim.Vehicles.SpawnedIn);
            Run(sim, 8 * Simulation.TickHz, seed: seed);
            foreach (SimPlayer p in sim.Players)
            {
                Assert.True(p.Vehicle is null || p.Seat == 0, $"seed {seed}: still riding in seat {p.Seat}");
                if (p.Vehicle is not null)
                    gunners++;
                else
                    out_++;
            }
        }
        Assert.InRange(gunners, 1, 5);
        Assert.True(out_ >= 10, $"{out_} got out");
    }

    /// <summary>
    /// Four riders spawned into a bunker, as the test above, with what the brain is told of the bunker's health set by
    /// <paramref name="health"/> (by tick) and, with <paramref name="refuse"/>, no gun seat ever given. How often each
    /// asked for the gun, and what became of them.
    /// </summary>
    private static (Dictionary<int, int> Asks, World World, Simulation Sim) RidersAt(Func<int, byte> health, bool refuse, int seconds, ulong seed)
    {
        Simulation sim = Field(seed);
        sim.Vehicles = Bunker(sim, 40, 32, team: 1, spawnShare: 1);
        for (int i = 0; i < 4; i++)
            sim.AddPlayer(PlayerKind.Bot, 1);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(Defended(36, 30));
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        Dictionary<int, int> asks = [];
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            for (int i = 0; i < observe.EntityCount; i++)
                if (observe.Entities[i].Kind == EntityKind.Vehicle)
                    observe.Entities[i].Health = health(t);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            int kept = 0;
            for (int i = 0; i < act.CommandCount; i++)
            {
                CommandRecord c = act.Commands[i];
                bool gun = c.Kind == CommandKind.Seat && c.TargetEntity != 0 && c.X == 0;
                if (gun)
                    asks[c.Slot] = asks.GetValueOrDefault(c.Slot) + 1;
                if (!gun || !refuse)
                    act.Commands[kept++] = c;
            }
            act.CommandCount = kept;
            sim.ApplyAct(act);
        }
        return (asks, world, sim);
    }

    /// <summary>
    /// 2026-12-26: a bunker whose gun is shot out still stands, with no health left. Nobody asks for that gun, riders get
    /// out, and it stays out while it is being repaired, until it is whole. Live, defenders asked for such guns 949 times.
    /// </summary>
    [Fact]
    public void Nobody_asks_for_a_guns_seat_while_the_gun_is_knocked_out()
    {
        const int WholeAt = 20 * Simulation.TickHz;
        int askedWhole = 0;
        for (ulong seed = 1; seed <= 3; seed++)
        {
            (Dictionary<int, int> asks, World world, Simulation sim) = RidersAt(t => t < 2 ? (byte)0 : (byte)Math.Min(253, t / 3), refuse: false, seconds: 20, seed);
            Assert.Empty(asks);
            Assert.All(sim.Players, p => Assert.Null(p.Vehicle));
            Assert.Equal(0, world.Stats.Faults);
            (asks, _, _) = RidersAt(t => t < 2 ? (byte)0 : t < WholeAt ? (byte)200 : (byte)254, refuse: false, seconds: 60, seed);
            askedWhole += asks.Values.Sum();
        }
        Assert.True(askedWhole > 0, "nobody took the gun once it was whole again");
    }

    /// <summary>A game that will not give the gun, for whatever reason of its own: asked once a sitting, then out, not asked for ever after from inside.</summary>
    [Fact]
    public void A_rider_refused_the_gun_gets_out_instead_of_asking_again()
    {
        int asked = 0;
        for (ulong seed = 1; seed <= 5; seed++)
        {
            (Dictionary<int, int> asks, _, Simulation sim) = RidersAt(_ => 254, refuse: true, seconds: 8, seed);
            asked += asks.Count;
            Assert.All(asks, k => Assert.Equal(1, k.Value));
            Assert.All(sim.Players, p => Assert.Null(p.Vehicle));
        }
        Assert.True(asked > 0);
    }

    /// <summary>
    /// On foot: defenders by an objective with a free bunker of their own
    /// side walk to it and take its gun; the other side never asks for it.
    /// </summary>
    [Fact]
    public void Defenders_by_their_objective_walk_to_a_free_bunker_and_take_its_gun()
    {
        Simulation sim = Field();
        sim.Vehicles = Bunker(sim, 40, 32, team: 1);
        for (int i = 0; i < 6; i++)
            sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(30 + 2 * i, 20), yaw: 0);
        for (int i = 0; i < 2; i++)
            sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(4, 58 - i), yaw: 0);
        World world = Run(sim, 60 * Simulation.TickHz, objectives: Defended(36, 30));
        Assert.True(world.Stats.MountsStarted >= 1, "nobody set off for the gun");
        Assert.True(sim.Vehicles.SeatTakes >= 1, $"seats taken {sim.Vehicles.SeatTakes}, refused {sim.Vehicles.SeatRefusals}");
        Assert.DoesNotContain("other team", sim.Vehicles.Refused.Keys);
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>Two doors 7 m in front of and behind the bunker's middle, on its own floor (the reference game's bunker has six).</summary>
    private const string FrontBackDoors = "[[7, 0, 0], [-7, 0, 0]]";

    /// <summary>
    /// 2026-12-21: a bunker with doors is got into only at a door, and its gun is manned from inside by a
    /// seat change. Defenders walk to a door, get in, and end up at the gun; nobody is refused for standing at no door.
    /// </summary>
    [Fact]
    public void Defenders_walk_to_a_bunker_door_get_in_and_move_to_its_gun()
    {
        Simulation sim = Field();
        sim.Vehicles = Bunker(sim, 40, 32, team: 1, doors: FrontBackDoors);
        for (int i = 0; i < 6; i++)
            sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(30 + 2 * i, 20), yaw: 0);
        for (int i = 0; i < 2; i++)
            sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(4, 58 - i), yaw: 0);
        World world = Run(sim, 60 * Simulation.TickHz, objectives: Defended(36, 30));
        Assert.True(world.Stats.MountsStarted >= 1, "nobody set off for the gun");
        Assert.True(sim.Vehicles.SeatSwitches >= 1, $"seats taken {sim.Vehicles.SeatTakes}, switches {sim.Vehicles.SeatSwitches}, refused {string.Join(", ", sim.Vehicles.Refused.Select(r => $"{r.Value} {r.Key}"))}");
        Assert.False(sim.Vehicles.Refused.TryGetValue("not at a door", out int notAtDoor) && notAtDoor > 2, $"{notAtDoor} refused at no door");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// 2026-12-21: riders leave a bunker with doors by a door they pick, standing on that door's floor; each bot
    /// has a door it likes, so the same bot in the same bunker picks the same door again with nothing else to go by.
    /// </summary>
    [Fact]
    public void Riders_leave_a_bunker_by_a_door_they_pick()
    {
        int byDoor = 0, total = 0;
        for (ulong seed = 1; seed <= 3; seed++)
        {
            Simulation sim = Field(seed);
            sim.Vehicles = Bunker(sim, 40, 32, team: 1, yawDeg: 0, spawnShare: 1, doors: FrontBackDoors);
            for (int i = 0; i < 4; i++)
                sim.AddPlayer(PlayerKind.Bot, 1);
            // Where each rider stands the tick it is out: at (47, 32) or (33, 32).
            Dictionary<SimPlayer, bool> inside = [];
            List<Vector2> outAt = [];
            World world = Run(sim, 8 * Simulation.TickHz, (s, _) =>
            {
                foreach (SimPlayer p in s.Players)
                {
                    bool now = p.Vehicle is not null;
                    if (inside.TryGetValue(p, out bool was) && was && !now)
                        outAt.Add(p.Position);
                    inside[p] = now;
                }
            }, seed: seed);
            byDoor += sim.Vehicles.DoorExits;
            total += sim.Vehicles.GetOffs;
            foreach (Vector2 at in outAt)
                Assert.True(MathF.Min(Vector2.Distance(at, new Vector2(47, 32)), Vector2.Distance(at, new Vector2(33, 32))) < 1.5f, $"seed {seed}: out at {at}, by neither door");
            Assert.Equal(world.Stats.DoorExits, sim.Vehicles.DoorExits);
        }
        Assert.True(total >= 6, $"{total} got out");
        Assert.Equal(total, byDoor);
    }

    /// <summary>
    /// 2026-12-15 (live): a fixed gun by a site its side took and that
    /// is now locked for good is not one to defend. With no fight anywhere,
    /// bots by their own live objective walk to the bunker's gun; the same
    /// bots by the same objective locked do not.
    /// </summary>
    [Fact]
    public void A_gun_by_a_site_locked_for_good_is_no_reason_to_sit_on_it()
    {
        int Mounts(bool locked)
        {
            int total = 0;
            for (ulong seed = 1; seed <= 3; seed++)
            {
                Simulation sim = Field(seed);
                sim.Vehicles = Bunker(sim, 40, 32, team: 1);
                for (int i = 0; i < 6; i++)
                    sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(30 + 2 * i, 20), yaw: 0);
                GoalsMessage site = Defended(36, 30);
                site.Goals[0].Id = 50; // the sandbox bunker reports itself as objective 0
                site.Goals[0].Locked = locked;
                World world = Run(sim, 60 * Simulation.TickHz, objectives: site, seed: seed);
                Assert.Equal(0, world.Stats.Faults);
                total += (int)world.Stats.MountsStarted;
            }
            return total;
        }
        Assert.True(Mounts(locked: false) >= 1, "nobody set off for the gun by their live objective");
        Assert.Equal(0, Mounts(locked: true));
    }

    /// <summary>
    /// Riding along: a person in the driver's seat of their side's vehicle
    /// gets a gunner and passengers from the bots close by, though no fight
    /// is near; the other side never asks.
    /// </summary>
    [Fact]
    public void Bots_get_into_a_vehicle_a_person_on_their_side_is_driving()
    {
        int boarded = 0;
        for (ulong seed = 1; seed <= 5; seed++)
        {
            Simulation sim = Field(seed);
            string file = Path.Combine(Path.GetTempPath(), $"bb-apc-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
            File.WriteAllText(file, """
                { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                    "seats": [ { "role": "driver", "mode": "drive" }, { "role": "gunner", "mode": "turret", "gun": 0 },
                               { "role": "passenger", "mode": "ride", "count": 4 } ],
                    "guns": [ { "items": [200], "pitch_deg": [-11, 57], "shots_to_overheat": 12, "cool_s": 2, "overheat_s": 5 } ] } ],
                  "items": [ { "id": 200, "class": "lmg", "fire": "auto", "mag": 250, "rounds_per_s": 2.2, "range_m": [0, 300] } ],
                  "placed": [ { "class": 0, "team": 1, "x": 40, "y": 32, "yaw_deg": 180, "eye_m": 2.6 } ] }
                """);
            sim.Vehicles = new SandboxVehicles(file, sim.Map);
            File.Delete(file);
            SimPlayer driver = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(42, 32), yaw: 0);
            SandboxVehicles.Put(driver, sim.Vehicles.All[0], 0);
            for (int i = 0; i < 5; i++)
                sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(30 + 2 * i, 24), yaw: 0);
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(36, 40), yaw: 0);
            World world = Run(sim, 40 * Simulation.TickHz, (s, _) =>
            {
                driver.Health = 100;
                s.Vehicles!.All[0].Health = 200;
            }, seed: seed);
            boarded += sim.Vehicles.SeatTakes;
            Assert.DoesNotContain("other team", sim.Vehicles.Refused.Keys);
            Assert.Same(sim.Vehicles.All[0], driver.Vehicle);
            Assert.Equal(0, world.Stats.Faults);
        }
        Assert.True(boarded >= 3, $"{boarded} seats taken in a person's vehicle over five matches");
    }

    /// <summary>A vehicle driven forward takes the respawns of its own squads only, and of the whole side when it names none.</summary>
    [Fact]
    public void A_forward_vehicle_is_its_own_squads_to_respawn_in()
    {
        Simulation sim = Field();
        string file = Path.Combine(Path.GetTempPath(), $"bb-squad-apc-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive" }, { "role": "passenger", "mode": "ride", "count": 4 } ] } ],
              "placed": [ { "class": 0, "team": 1, "x": 40, "y": 32, "yaw_deg": 0, "spawn_share": 0.03, "squads": [2] },
                          { "class": 0, "team": 1, "x": 40, "y": 40, "yaw_deg": 0, "spawn_share": 0.03 } ] }
            """);
        SandboxVehicles vehicles = new(file, sim.Map);
        File.Delete(file);
        SimPlayer p = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(20, 20), yaw: 0);
        Assert.Empty(vehicles.ForwardFor(p));
        foreach (SandboxVehicles.SimVehicle v in vehicles.All)
            v.Position.X += vehicles.File.ForwardM + 5;
        int squad = 3;
        vehicles.SquadOf = _ => squad;
        Assert.Same(vehicles.All[1], Assert.Single(vehicles.ForwardFor(p)));
        squad = 2;
        Assert.Equal(2, vehicles.ForwardFor(p).Count);
        Rng rng = new(5);
        Assert.True(vehicles.SpawnIn(p, ref rng, vehicles.All[0], chose: true));
        Assert.Same(vehicles.All[0], p.Vehicle);
    }

    /// <summary>A vehicle a hack opens (the reference game's transport) is not there before the hack, comes at it whole, and once lost waits for the next one.</summary>
    [Fact]
    public void A_transport_is_there_only_once_its_console_is_hacked()
    {
        Simulation sim = Field();
        string file = Path.Combine(Path.GetTempPath(), $"bb-held-transport-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """
            { "respawn_s": 20, "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 150, "reach_m": 4.5, "seats": [ { "role": "driver", "mode": "drive" } ] } ],
              "placed": [ { "class": 0, "team": 0, "x": 40, "y": 32, "yaw_deg": 0, "point": 9, "opens_with": 0 } ] }
            """);
        SandboxVehicles vehicles = new(file, sim.Map);
        File.Delete(file);
        bool hacked = false;
        vehicles.Opened = (_, _) => hacked;
        vehicles.Lost = (_, _) => hacked = false;
        SandboxVehicles.SimVehicle transport = vehicles.All[0];
        SimPlayer enemy = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(20, 20), yaw: 0);
        void At(float now) => vehicles.StepVehicles([], now, 1f / 30, sim.Map, [], (_, _, _) => { });
        At(0);
        Assert.False(transport.Alive);
        At(60);
        Assert.False(transport.Alive);
        hacked = true;
        At(61);
        Assert.True(transport.Alive);
        Assert.Equal(150, transport.Health);
        vehicles.Hurt(transport, 500, enemy, [], (_, _, _) => { });
        At(100);
        Assert.False(transport.Alive);
        hacked = true;
        At(101);
        Assert.True(transport.Alive);
    }

    /// <summary>The manifest's new vocabulary round-trips through the JSON the wire carries.</summary>
    [Fact]
    public void The_vehicles_manifest_round_trips()
    {
        Simulation sim = Field();
        sim.Vehicles = Bunker(sim, 40, 32, team: 1, yawArc: "[-40, 40]");
        Manifest manifest = Json.Decode<Manifest>(Json.Encode(sim.BuildManifest()));
        Assert.Equal(["fire"], manifest.Control("turret").Actions);
        Assert.True(manifest.HasControl("ride"));
        VehicleSpec bunker = Assert.Single(manifest.Vehicles);
        Assert.False(bunker.Moves);
        Assert.Equal(5, bunker.Seats.Sum(s => s.Count));
        Assert.Equal([-40f, 40f], bunker.Guns[0].YawDeg!);
        Assert.Equal(80, bunker.Guns[0].ShotsToOverheat);
        Assert.Contains(manifest.KitCatalog, i => i.Id == 200);
    }
}
