using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Getting out of a vehicle that is being shot to pieces (VehicleRacingModule.BailOut.cs).</summary>
public sealed class BailOutTests
{
    private const int Crew = 6;

    /// <summary>A full vehicle on a long way, far from any enemy. Every tick it loses what <paramref name="hit"/> says, and the crew hears of it; returns when each got out for that (seconds, NaN never) and the share of its health left then.</summary>
    private static List<(Agent Who, float At, float Health)> Ride(ulong seed, float seconds, Func<int, float> hit, float health = 1, Action<SandboxVehicles.SimVehicle, World, int>? each = null)
    {
        GridMap map = new("open", 800, 200, 1, new byte[800 * 200], [new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(20, 100), 4), new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(780, 100), 4)]);
        Simulation sim = new(map, 40 + seed);
        // Something to ride to, too far to be there before the test ends.
        string posts = Path.GetTempFileName();
        File.WriteAllText(posts, """{ "objectives": [ { "id": 0, "name": "Post", "x": 760, "y": 100, "z": 0, "radius": 2.5, "owner": 1, "requires": [], "work": 3, "hold": 20, "undo": 3, "retake": true } ] }""");
        sim.Interacts = new InteractObjectives(posts);
        File.Delete(posts);
        sim.Vehicles = DriveTests.Vehicles(sim, """{ "class": 0, "team": 0, "x": 60, "y": 100, "z": 0, "yaw_deg": 0, "eye_m": 2.6 }""");
        for (int i = 0; i < Crew; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 90 + 3 * i));
        World world = new(1, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true, Seed = seed, WaitForDriveRoutes = true, BailOutUnderFire = true });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        SandboxVehicles.SimVehicle v = sim.Vehicles.All[0];
        v.Health = health * v.Spec.Health;
        for (int i = 0; i < Crew; i++)
            SandboxVehicles.Put(sim.Players[i], v, i);
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        (float At, float Health)[] left = [.. Enumerable.Repeat((float.NaN, float.NaN), Crew)];
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            float lost = t < 15 ? 0 : hit(t); // a moment to sit down first
            v.Health = MathF.Max(1, v.Health - lost);
            sim.FillObserve(observe);
            sim.FillEvents(events);
            if (lost > 0)
                events.Add(new EventRecord { Kind = EventKind.Damage, A = v.Id, Value = lost, X = 1 });
            world.OnEvents(events);
            world.Tick(observe, act);
            each?.Invoke(v, world, t);
            bool[] going = [.. world.Agents.OrderBy(a => a.Slot).Select(a => !double.IsNaN(a.Vehicle.BailAt))];
            sim.ApplyAct(act);
            for (int i = 0; i < Crew; i++)
                if (float.IsNaN(left[i].At) && going[i] && !v.Seats.Contains(sim.Players[i]))
                    left[i] = (t / (float)Simulation.TickHz, v.Health / v.Spec.Health);
        }
        Assert.Equal(0, world.Stats.Faults);
        return [.. left.Select((l, i) => (world.Agents.First(a => a.Slot == i), l.At, l.Health))];
    }

    /// <summary>Fire that takes a twentieth of its health a second: the crew comes out before the end, one after another and not all at once.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_crew_under_sustained_fire_gets_out_one_after_another(int seed)
    {
        List<(Agent Who, float At, float Health)> crew = Ride((ulong)seed, 24, _ => 10f / Simulation.TickHz);
        string all = string.Join(", ", crew.Select(c => $"{c.At:F1} s at {c.Health:P0}"));
        Assert.True(crew.Count(c => !float.IsNaN(c.At)) >= 4, all); // one or two may have got off before for a reason of their own
        crew.RemoveAll(c => float.IsNaN(c.At));
        Assert.True(crew.All(c => c.Health is > 0.03f and < 0.42f), all);
        float[] at = [.. crew.Select(c => c.At).Order()];
        Assert.True(at.Distinct().Count() >= crew.Count - 1, all);
        Assert.True(at[^1] - at[0] > 0.7f, all);
    }

    [Fact]
    public void The_timid_get_out_with_more_of_it_left_than_the_bold()
    {
        List<(float Bold, float At)> seen = [];
        for (ulong seed = 1; seed <= 12; seed++)
            Ride(seed, 0.2f, _ => 0, each: (_, world, t) =>
            {
                if (t == 4)
                    foreach (Agent a in world.Agents)
                        seen.Add((0.55f * a.P.Nerve + 0.25f * a.P.Aggression + 0.2f * a.Mind.Stubbornness, world.Vehicles.BailsAt(a, world.Ctx.VehicleList[0])));
            });
        List<(float Bold, float At)> order = [.. seen.OrderBy(s => s.Bold)];
        int third = order.Count / 3;
        Assert.True(third >= 20);
        Assert.InRange(order.Take(third).Average(s => s.At), 0.24f, 0.36f);
        Assert.InRange(order.TakeLast(third).Average(s => s.At), 0.1f, 0.2f);
        Assert.All(seen, s => Assert.InRange(s.At, 0.09f, 0.39f));
    }

    /// <summary>A stray bullet now and then, on a vehicle in any state, moves nobody.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(0.2f)]
    public void Stray_fire_gets_nobody_out(float health)
    {
        List<(Agent Who, float At, float Health)> crew = Ride(1, 12, t => t % 45 == 0 ? 0.5f : 0, health);
        Assert.All(crew, c => Assert.True(float.IsNaN(c.At), $"out at {c.At:F1} s"));
    }
}
