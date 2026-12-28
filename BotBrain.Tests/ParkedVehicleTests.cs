using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Vehicles that go nowhere (VehicleRacingModule.Wedged.cs, 2026-12-27): in a live match two crews sat in vehicles jammed in
/// a corner for 28 and 23 minutes.
/// </summary>
public sealed class ParkedVehicleTests
{
    /// <summary>A vehicle of side 0 standing by an objective its side has still to take (so nobody means to drive it), and a crew aboard.</summary>
    private static (Simulation Sim, World World, SandboxVehicles.SimVehicle Hull) Scene(ulong seed, bool rule, params int[] seats)
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 5);
        sim.Vehicles = DriveTests.Vehicles(sim, """{ "class": 0, "team": 0, "x": 60, "y": 128, "yaw_deg": 0, "eye_m": 2.6 }""");
        SandboxVehicles.SimVehicle hull = sim.Vehicles.All[0];
        foreach (int seat in seats)
            SandboxVehicles.Put(sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(62, 128)), hull, seat);
        TuningProfile tuning = new();
        tuning.Driving.LeaveTheParked = rule;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 100, Y = 128, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] }] });
        return (sim, world, hull);
    }

    private static void Play(Simulation sim, World world, float seconds, Action<float>? each = null)
    {
        ObserveFrame observe = new();
        ActFrame act = new();
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            each?.Invoke(t / (float)Simulation.TickHz);
            sim.FillObserve(observe);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// The side fights 60 m off all the while, where the gunner sees nobody: a gun that far off, behind whatever is between,
    /// has nothing to do. Its gunner gets off within half a minute; until 2026-12-27 it sat there as long as the fight lasted.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_gunner_leaves_a_parked_vehicle_though_there_is_a_fight_out_of_its_sight(bool rule)
    {
        for (ulong seed = 1; seed <= 4; seed++)
        {
            (Simulation sim, World world, SandboxVehicles.SimVehicle hull) = Scene(seed, rule, 1);
            SimPlayer gunner = hull.Seats[1]!;
            float left = float.NaN;
            Play(sim, world, 60, t =>
            {
                world.Shooter.AddContact(0, new Vector2(60, 188));
                if (float.IsNaN(left) && gunner.Vehicle is null)
                    left = t;
            });
            if (rule)
                Assert.InRange(left, 10f, 30f);
            else
                Assert.True(float.IsNaN(left), $"seed {seed}: left after {left:F0} s with the rule off");
            Assert.Equal(rule ? 1 : 0, world.Stats.GunLeaves[(int)GunLeave.Quiet]);
        }
    }

    /// <summary>With the fight close by, the gun has work: the gunner stays.</summary>
    [Fact]
    public void A_gunner_with_the_enemy_in_its_sights_stays_at_a_parked_vehicles_gun()
    {
        (Simulation sim, World world, SandboxVehicles.SimVehicle hull) = Scene(1, true, 1);
        SimPlayer gunner = hull.Seats[1]!, foe = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(95, 128), yaw: MathF.PI);
        Play(sim, world, 45, _ =>
        {
            foe.Health = 100;
            foe.Alive = true;
        });
        Assert.Same(hull, gunner.Vehicle);
    }

    /// <summary>A person sits at the wheel and does not drive: their crew waits for them.</summary>
    [Fact]
    public void A_gunner_waits_for_a_person_at_the_wheel()
    {
        (Simulation sim, World world, SandboxVehicles.SimVehicle hull) = Scene(1, true, 1);
        SimPlayer gunner = hull.Seats[1]!;
        SandboxVehicles.Put(sim.AddPlayer(PlayerKind.Human, 0, new Vector2(62, 126)), hull, 0);
        Play(sim, world, 40, _ => world.Shooter.AddContact(0, new Vector2(60, 188)));
        Assert.Same(hull, gunner.Vehicle);
    }

    /// <summary>
    /// A hull that is held fast (its driver steers and the body moves nowhere): two drivers give it up, then nobody takes its
    /// wheel for three quarters of a minute, and those aboard get out. Moved somewhere else, it is a vehicle like any other.
    /// </summary>
    [Fact]
    public void A_vehicle_given_up_twice_at_one_place_is_left_alone_until_it_has_moved()
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 5);
        sim.Vehicles = DriveTests.Vehicles(sim, """{ "class": 0, "team": 0, "x": 24, "y": 128, "yaw_deg": 0, "eye_m": 2.6 }""");
        SandboxVehicles.SimVehicle hull = sim.Vehicles.All[0];
        for (int i = 0; i < 8; i++)
            SandboxVehicles.Put(sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(26, 128)), hull, 7 - i);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 3, WaitForDriveRoutes = true });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 230, Y = 128, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] }] });
        Vector3 held = hull.Position;
        double wedgedAt = double.NaN;
        int drivers = 0, longest = 0, aboard = -1;
        SimPlayer? last = null;
        Play(sim, world, 420, t =>
        {
            // Back where it was, as if the walls held it.
            Hold();
            if (hull.Seats[0] is { } at && at != last)
                drivers++;
            last = hull.Seats[0];
            // Players go on coming back into the game in it, as they do in a live match.
            if (hull.Seats.All(x => x is null) && t % 5 < 0.02f && (world.Ctx.VehicleList.Count == 0 || !world.Vehicles.Wedged(world.Ctx.VehicleList[0])))
                foreach ((SimPlayer p, int k) in sim.Players.Where(p => p.Alive).Take(6).Select((p, k) => (p, k)))
                    SandboxVehicles.Put(p, hull, 7 - k);
            WorldContext.VehicleState v = world.Ctx.VehicleList.Count > 0 ? world.Ctx.VehicleList[0] : null!;
            if (v is null || !world.Vehicles.Wedged(v))
                return;
            wedgedAt = double.IsNaN(wedgedAt) ? t : wedgedAt;
            if (t - wedgedAt is > 14 and < 40)
            {
                aboard = Math.Max(aboard, hull.Seats.Count(s => s is not null));
                longest += hull.Seats[0] is null ? 0 : 1;
            }
        });
        Assert.False(double.IsNaN(wedgedAt), $"never wedged; {drivers} drivers, {world.Stats.DrivesGivenUp} given up");
        Assert.True(drivers >= 2, $"{drivers} drivers");
        Assert.Equal(0, longest);
        Assert.Equal(0, aboard);
        Assert.True(world.Stats.VehiclesWedged >= 1);
        // Somewhere else: free again at once.
        held += new Vector3(40, 0, 0);
        Play(sim, world, 1, _ => Hold());
        Assert.False(world.Vehicles.Wedged(world.Ctx.VehicleList[0]));

        void Hold()
        {
            hull.Position = held;
            if (hull.Motion is { } motion)
                (motion.Position, motion.Speed) = (held, 0f);
        }
    }
}
