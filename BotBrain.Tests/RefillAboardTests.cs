using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Getting into a vehicle that heals and refills whoever is aboard (VehicleRacingModule.Refill.cs, 2026-12-28). Until then
/// nothing told the brain that a vehicle does that: a hurt player walked past an open bunker.
/// </summary>
public sealed class RefillAboardTests
{
    /// <summary>One player of side 1 and a bunker of its side with two doors, 24 m off.</summary>
    private static (Simulation Sim, World World, SimPlayer Bot, SandboxVehicles.SimVehicle Hull) Scene(ulong seed,
        string effects = "\"heal\", \"resupply\"", bool on = true, bool moves = false, byte team = 1, float x = 40)
    {
        Simulation sim = new(MapGenerator.Generate(5, 128, buildings: false), 5);
        string file = Path.Combine(Path.GetTempPath(), $"bb-refill-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, $$"""
            { "vehicles": [ { "id": 0, "class": "{{(moves ? "wheeled" : "emplacement")}}", "moves": {{(moves ? "true" : "false")}}, "health": 175, "reach_m": 4,
                {{(moves ? "" : "\"doors\": [[-3, 1, 0], [-3, -1, 0]], \"door_reach_m\": 2,")}} "occupant_effects": [{{effects}}],
                "seats": [ { "role": "passenger", "mode": "ride", "count": 2 } ] } ],
              "placed": [ { "class": 0, "team": {{team}}, "x": 64, "y": 64, "yaw_deg": 180, "eye_m": 2.5 } ] }
            """);
        sim.Vehicles = new SandboxVehicles(file, sim.Map);
        File.Delete(file);
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(x, 64), yaw: 0);
        TuningProfile tuning = new();
        tuning.Gear.RefillAboard = on;
        World world = new(1, Json.Decode<Manifest>(Json.Encode(sim.BuildManifest())), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        return (sim, world, bot, sim.Vehicles.All[0]);
    }

    private static bool Play(Simulation sim, World world, float seconds, Func<float, bool>? until = null)
    {
        ObserveFrame observe = new();
        ActFrame act = new();
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            if (until?.Invoke(t / (float)Simulation.TickHz) == true)
                return true;
        }
        Assert.Equal(0, world.Stats.Faults);
        return false;
    }

    private static string Told(World world, SimPlayer bot)
    {
        Agent a = world.Agents[0];
        return $"{a.Goal}, {a.Trace.Why}, at {bot.Position}, health {bot.Health}, {world.Stats.RefillTrips} trips, {world.Stats.MountStalls} stalls, reserve {bot.Reserve} of {a.Supply.ReserveFull}, scale {world.Ctx.Scaled(1):F2}, "
            + string.Join(" ", Enumerable.Range(0, a.Trace.ScoreCount).Select(i => $"{a.Trace.ScoreGoals[i]} {a.Trace.Scores[i]:F2}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_hurt_player_goes_into_a_vehicle_that_heals_and_comes_out_whole(bool moves)
    {
        int others = 0;
        for (ulong seed = 1; seed <= 8; seed++)
        {
            (Simulation sim, World world, SimPlayer bot, SandboxVehicles.SimVehicle hull) = Scene(seed, moves: moves);
            Play(sim, world, 1);
            // The sandbox mends people by itself 5 s after a hit: held hurt until it is inside, and hit just now until it is out.
            if (!Play(sim, world, 40, _ => { bot.Health = 35; return bot.Vehicle == hull; }))
            {
                Assert.True(++others <= 2, $"seed {seed}: never got in ({Told(world, bot)})"); // one or two camp somewhere with their wounds
                continue;
            }
            float left = 0;
            Assert.True(Play(sim, world, 20, t => { left = t; bot.SinceDamage = 0; return bot.Vehicle is null; }), $"seed {seed}: never got out");
            Assert.True(bot.Health >= 95, $"seed {seed}: left with {bot.Health} after {left:F1} s");
            Assert.InRange(left, 4f, 13f);
            Assert.Equal((1, 1, 1), (world.Stats.RefillTrips, world.Stats.RefillsBoarded, world.Stats.RefillsFull));
            Assert.False(Play(sim, world, 15, _ => bot.Vehicle is not null), $"seed {seed}: back in with nothing the matter");
        }
    }

    [Theory]
    [InlineData("whole")]
    [InlineData("it does not heal")]
    [InlineData("the other side's")]
    [InlineData("off")]
    [InlineData("full")]
    [InlineData("under way")]
    public void Nobody_gets_in_for_nothing(string why)
    {
        for (ulong seed = 1; seed <= 3; seed++)
        {
            (Simulation sim, World world, SimPlayer bot, SandboxVehicles.SimVehicle hull) = Scene(seed,
                effects: why == "it does not heal" ? "" : "\"heal\", \"resupply\"", on: why != "off", moves: why == "under way", team: why == "the other side's" ? (byte)0 : (byte)1);
            if (why == "full")
                for (int s = 0; s < 2; s++)
                    SandboxVehicles.Put(sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(64, 60 + s)), hull, s);
            Play(sim, world, 1);
            if (why == "under way")
                world.Ctx.VehicleList[0].MovingAt = double.MaxValue;
            Play(sim, world, 15, _ =>
            {
                bot.Health = why == "whole" ? 100 : 35;
                return bot.Vehicle is not null;
            });
            Assert.True(world.Stats.RefillTrips == 0, $"seed {seed}: it set out");
        }
    }

    /// <summary>Short of ammunition does it too, and there it is refilled.</summary>
    [Fact]
    public void A_player_short_of_ammunition_is_refilled_inside()
    {
        int seen = 0;
        for (ulong seed = 1; seen < 4; seed++)
        {
            (Simulation sim, World world, SimPlayer bot, SandboxVehicles.SimVehicle hull) = Scene(seed, effects: "\"resupply\"");
            if (world.Agents[0].P.Camper > 0.5f || world.Agents[0].P.Savvy < 0.4f)
                continue; // sits on, whatever it has left; or does not think of it
            seen++;
            Play(sim, world, 1);
            int full = bot.Reserve;
            bot.Reserve = 0;
            Assert.True(Play(sim, world, 40, _ => bot.Vehicle == hull), $"seed {seed}: never got in ({Told(world, bot)})");
            Assert.True(Play(sim, world, 20, _ => bot.Vehicle is null), $"seed {seed}: never got out");
            Assert.True(bot.Reserve + bot.Ammo >= 0.9f * full, $"seed {seed}: left with {bot.Reserve} of {full}");
        }
    }

    /// <summary>With an enemy in sight only the badly hurt, and only some of them, into one a few steps off that does not lie toward the enemy.</summary>
    [Theory]
    [InlineData(20, 40, true)]
    [InlineData(20, 82, null)]
    [InlineData(80, 40, false)]
    public void The_badly_hurt_duck_in_with_an_enemy_in_sight(int health, float enemyX, bool? some)
    {
        int ducked = 0, saw = 0;
        for (ulong seed = 1; seed <= 24; seed++)
        {
            (Simulation sim, World world, SimPlayer bot, _) = Scene(seed, x: 58);
            SimPlayer foe = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(enemyX, 64), yaw: enemyX < 58 ? 0 : MathF.PI);
            bot.Yaw = enemyX < 58 ? MathF.PI : 0;
            // Whole until it has seen them: hurt before, it would go in quietly.
            bool seen = false;
            Play(sim, world, 8, _ =>
            {
                seen |= WorldContext.SeesAnyone(world.Agents[0]);
                (foe.Health, foe.Alive, foe.SinceDamage) = (100, true, 0);
                (bot.Health, bot.SinceDamage) = (seen ? health : 100, 0);
                return world.Stats.DuckedIn > 0 || seen && !WorldContext.SeesAnyone(world.Agents[0]);
            });
            saw += seen ? 1 : 0;
            // Some have walked past the vehicle by then: it lies behind them, and that is where they go. Never toward the enemy.
            Vector2 there = new Vector2(64, 64) - bot.Position, enemy = foe.Position - bot.Position;
            if (world.Stats.DuckedIn > 0)
                Assert.True(Vector2.Dot(Vector2.Normalize(there), Vector2.Normalize(enemy)) < 0.6f, $"seed {seed}: toward the enemy, from {bot.Position}");
            ducked += (int)world.Stats.DuckedIn;
        }
        Assert.True(saw >= 8, $"only {saw} of 24 saw the enemy");
        Assert.True(some switch { true => ducked >= 3 && ducked < saw, false => ducked == 0, _ => ducked < saw / 2 }, $"{ducked} of {saw} ducked in");
    }
}
