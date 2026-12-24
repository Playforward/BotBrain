using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Racing, armed cars, boats and aircraft, brain and simulator together, on made-up levels (VehicleArenas.cs).</summary>
public sealed class VehicleModesTests
{
    private static void Say(string what, Simulation sim, World world)
    {
        if (Environment.GetEnvironmentVariable("SAY") is not null)
            Console.WriteLine($"== {what}\n{sim.Summary()}\n{world.Stats.Report(sim.Players.Count, Simulation.TickHz)}");
    }

    private static void Trace(Simulation s, World w)
    {
        if (Environment.GetEnvironmentVariable("SAY") is null || s.Tick % 60 != 0 || s.Tick > 2400)
            return;
        Console.WriteLine($"DBG {s.Tick / 30}: " + string.Join(" | ", s.Players.Take(4).Select(p => p.Vehicle is { Motion: { } m } v && w.Agents[p.Slot] is var a
            ? $"({v.Position.X:F0},{v.Position.Y:F0}) v{m.Speed:F0} {m.BlockedBy} yaw{m.Yaw * 57.3f:F0} st({a.Vehicle.DriveStick.X:F1},{a.Vehicle.DriveStick.Y:F1}) {a.Vehicle.DrivePhase} n{a.Vehicle.DrivePath.Count}/{a.Vehicle.DrivePathIndex} to({a.Vehicle.DrivePark.X:F0},{a.Vehicle.DrivePark.Y:F0}){(a.Vehicle.DriveJob is null ? "" : "J")}{(a.Vehicle.DriveNeedsReroute ? "R" : "")}" : "out")));
    }

    [Fact]
    public void Racers_get_round_the_track_and_finish_apart()
    {
        (Simulation sim, World world) = VehicleArenas.Play(VehicleArenas.Track(), VehicleArenas.Grid(8), 8, 150, course: VehicleArenas.Course(3));
        Say("race", sim, world);
        if (Environment.GetEnvironmentVariable("SAY") is not null)
        {
            RacingLine line = world.Vehicles.CourseLineForTest(0)!;
            Console.WriteLine($"DBG ideal lap {line.Speed.Sum(s => line.StepM / s):F1} s, {line.Count * line.StepM:F0} m; places " + string.Join(" ", sim.Players.Select(p => (Craft: VehicleRacingModule.RaceCraftForTest(world.Agents[p.Slot]), Time: sim.Racers[p.Id].FinishedAt)).OrderBy(p => p.Time).Select(p => $"{p.Craft:F2}:{p.Time:F0}")));
        }
        Assert.Equal(8, sim.Racers.Count);
        Assert.True(sim.Racers.Values.Count(r => !float.IsNaN(r.FinishedAt)) >= 7, sim.Summary());
    }

    [Fact]
    public void Armed_drivers_with_no_objective_hunt_each_other()
    {
        (Simulation sim, World world) = VehicleArenas.Play(VehicleArenas.Town(), VehicleArenas.Rows(1, 4, 60, 640, 350, 14), 8, 150);
        Say("cars", sim, world);
        Assert.True(sim.Vehicles!.DestroyedOf.Sum() >= 1, sim.Summary());
    }

    [Fact]
    public void Boats_keep_to_the_water_and_fight_on_it()
    {
        int ashore = 0;
        GridMap lake = VehicleArenas.Lake();
        (Simulation sim, World world) = VehicleArenas.Play(lake, VehicleArenas.Rows(2, 3, 80, 320, 200, 16), 6, 150,
            each: (s, w) => { Trace(s, w); ashore += s.Vehicles!.All.Count(v => !lake.Nav!.InWater(v.Position)); });
        Say("boats", sim, world);
        Assert.Equal(0, ashore);
        Assert.True(sim.Vehicles!.DrivenMeters > 1500, sim.Summary());
    }

    [Theory]
    [InlineData(3, "gunships")]
    [InlineData(4, "fighters")]
    public void Pilots_take_off_fight_and_do_not_fly_into_things(int cls, string what)
    {
        (Simulation sim, World world) = VehicleArenas.Play(VehicleArenas.Town(), VehicleArenas.Rows(cls, 3, 40, 660, 350, 40), 6, 150);
        Say(what, sim, world);
        Assert.True(sim.Vehicles!.FlownSeconds > 300, sim.Summary());
        Assert.True(sim.Vehicles.Crashes <= 2, sim.Summary());
    }
}
