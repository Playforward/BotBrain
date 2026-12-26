using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The objective kinds the reference game's other modes need (2026-12-02): a <c>carry</c>
/// objective (the vehicle-stealing mode's transport, driven into its arrival) and an
/// objective that opens for the team holding enough of three (the three-team mode's
/// D), with three teams in the sandbox.
/// </summary>
public sealed class ModesTests
{
    private static string Temp(string json)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-modes-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        return file;
    }

    /// <summary>An open field, a transport of team 0's at its west end shut until objective 0 is team 0's, and its arrival (objective 1) at the east end.</summary>
    private static Simulation Transport(int hackOwner, out SandboxVehicles.SimVehicle transport)
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 7);
        string objectives = Temp($$"""
            { "objectives": [
                { "id": 0, "name": "Transport", "x": 24, "y": 120, "z": 0, "radius": 2.5, "owner": {{hackOwner}}, "requires": [], "work": 3, "hold": 20, "undo": 3, "retake": true },
                { "id": 1, "name": "Arrival", "x": 236, "y": 128, "z": 0, "radius": 6, "owner": 1, "requires": [0], "retake": false,
                  "carry": { "carry_point": 9, "score": 400 } } ],
              "bleed": { "posts": [], "every": 15, "points": [0], "flat": [1, 0], "start": [1200, 1000], "clock": 1200 } }
            """);
        sim.Interacts = new InteractObjectives(objectives);
        File.Delete(objectives);
        string vehicles = Temp("""
            { "vehicles": [ { "id": 0, "class": "wheeled", "moves": true, "health": 200, "reach_m": 4.5,
                "seats": [ { "role": "driver", "mode": "drive", "shielded": true }, { "role": "passenger", "mode": "ride", "count": 4 } ], "guns": [],
                "drive": { "top_speed_ms": 20, "reverse_speed_ms": 5, "accel_ms2": 4, "brake_ms2": 6, "turn_radius_m": 6, "max_yaw_deg_s": 60, "length_m": 5.2, "width_m": 2.6 } } ],
              "items": [],
              "placed": [ { "class": 0, "team": 0, "x": 24, "y": 128, "yaw_deg": 0, "eye_m": 2.6, "point": 9, "opens_with": 0 } ] }
            """);
        sim.Vehicles = new SandboxVehicles(vehicles, sim.Map, sim.Interacts.Infos().ToList());
        File.Delete(vehicles);
        SandboxVehicles fleet = sim.Vehicles;
        InteractObjectives played = sim.Interacts;
        played.CarriedAt = fleet.Carried;
        played.Delivered = point => fleet.Retire(point, sim.Map);
        fleet.Opened = (id, team) => played.Holds(id, team);
        fleet.Lost = played.Lose;
        transport = fleet.All[0];
        return sim;
    }

    private static World Run(Simulation sim, int ticks, Action<int>? eachTick = null)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 1 });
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
            foreach (Agent a in world.Agents)
                if (a.Vehicle.DriveJob is { IsCompleted: false } job && observe.Tick >= a.Vehicle.DriveJobTick)
                    SpinWait.SpinUntil(() => job.IsCompleted, TimeSpan.FromSeconds(5));
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            eachTick?.Invoke(t);
        }
        return world;
    }

    /// <summary>The objective says which vehicle it wants brought in: the brain is told primitive "carry" with the vehicle as its attached entity.</summary>
    [Fact]
    public void A_carry_objective_names_its_vehicle()
    {
        Simulation sim = Transport(0, out SandboxVehicles.SimVehicle transport);
        CarryItemGoal arrival = Assert.IsType<CarryItemGoal>(sim.BuildObjectives().Goals.OfType<PlaceGoal>().Single(o => o.Id == 1 && o is not CaptureZoneGoal));
        Assert.Equal(transport.Id, arrival.AttachedEntity);
        Assert.Equal([0], arrival.Requires);
    }

    /// <summary>
    /// Team 0 holds the transport's hack: a bot beside it takes the wheel,
    /// drives it the length of the field into the arrival (not parking
    /// short), the arrival is team 0's for good, and team 1 loses its points.
    /// </summary>
    [Fact]
    public void A_bot_brings_a_hacked_transport_into_its_arrival()
    {
        Simulation sim = Transport(0, out SandboxVehicles.SimVehicle transport);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(28, 131));
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(22, 133));
        float arrivedAt = -1;
        string log = "";
        World world = Run(sim, 30 * 90, t =>
        {
            if (arrivedAt < 0 && sim.Interacts!.StateOf(1).Owner == 0)
                arrivedAt = t / 30f;
            if (t % 150 == 0)
                log += $"\nt {t / 30} ({transport.Position.X:F0},{transport.Position.Y:F0}) driver {(transport.Seats[0] is null ? "none" : "in")}";
        });
        Assert.True(arrivedAt > 0, $"the transport never arrived{log}");
        Assert.True(world.Stats.CarryDrives >= 1);
        Assert.True(transport.Retired);
        Assert.Contains("Arrival: brought in", sim.Interacts!.Summary());
    }

    /// <summary>
    /// A hacked transport cannot be un-hacked (the reference game's canDeactivate false): its console is told as locked, the defenders'
    /// work on it does nothing, and only the transport's loss gives it back.
    /// </summary>
    [Fact]
    public void A_hacked_console_stays_hacked_until_its_transport_is_lost()
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 7);
        string file = Temp("""
            { "objectives": [ { "id": 0, "name": "Transport", "x": 24, "y": 120, "z": 0, "radius": 2.5, "owner": 1, "requires": [], "work": 1, "hold": 0, "undo": 1, "retake": false } ] }
            """);
        InteractObjectives played = sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        List<EventRecord> events = [];
        void Work(byte team)
        {
            SimPlayer p = sim.AddPlayer(PlayerKind.Bot, team, new Vector2(24, 120));
            p.Z = 0;
            p.Held = Simulation.BitInteract;
            for (int i = 0; i < 90; i++)
                played.Step([p], events, i / 30f);
        }
        Work(0);
        Assert.Equal((0, 1f), played.StateOf(0));
        Assert.True(played.Infos().Single().Locked);
        Assert.Equal((uint)ObjectiveFlags.Locked, events[^1].C);
        Work(1);
        Assert.Equal((0, 1f), played.StateOf(0));
        played.Lose(0, events);
        Assert.Equal((1, 1f), played.StateOf(0));
        Assert.False(played.Infos().Single().Locked);
        Assert.Equal((uint)ObjectiveFlags.None, events[^1].C);
    }

    /// <summary>Riders and shielded gunners are inside the hull: nothing but the vehicle's own end reaches them.</summary>
    [Fact]
    public void Riders_are_inside_the_hull()
    {
        Simulation sim = Transport(0, out SandboxVehicles.SimVehicle transport);
        SimPlayer p = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(28, 131));
        Assert.False(SandboxVehicles.Enclosed(p));
        p.Vehicle = transport;
        p.Seat = 1;
        Assert.True(SandboxVehicles.Enclosed(p));
    }

    /// <summary>A hacked transport under fire at a fifth of its health: its driver stays with it (an ordinary vehicle's gets out at a quarter).</summary>
    [Fact]
    public void A_transports_driver_stays_with_it_when_it_is_badly_hurt()
    {
        Simulation sim = Transport(0, out SandboxVehicles.SimVehicle transport);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(28, 131));
        SimPlayer enemy = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(236, 20));
        int driven = 0, left = 0;
        World world = Run(sim, 30 * 40, t =>
        {
            if (sim.Interacts!.StateOf(1).Owner == 0)
                return;
            if (transport.Seats[0] is not null)
                driven++;
            else if (driven > 0)
                left++;
            if (driven == 30)
                sim.Vehicles!.Hurt(transport, transport.Health * 0.8f, enemy, sim.Events, (_, _, _) => { });
            else if (driven > 30 && t % 30 == 0)
                sim.Vehicles!.Hurt(transport, 0.5f, enemy, sim.Events, (_, _, _) => { });
        });
        Assert.True(driven > 60, $"driven {driven} ticks");
        Assert.Equal(0, left);
        Assert.Equal(0, sim.Interacts!.StateOf(1).Owner);
    }

    /// <summary>A hacked transport left empty on the road, far from everyone: one of its side comes back for it and brings it in.</summary>
    [Fact]
    public void A_transport_standing_empty_far_away_is_fetched()
    {
        Simulation sim = Transport(0, out SandboxVehicles.SimVehicle transport);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(140, 128));
        World world = Run(sim, 30 * 10);
        Assert.True(world.Agents.Any(a => a.Goal == Goal.Mount && a.Vehicle.MountVehicle == transport.Id), "nobody goes back for it");
        sim = Transport(0, out transport);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(140, 128));
        Run(sim, 30 * 100);
        Assert.Equal(0, sim.Interacts!.StateOf(1).Owner);
    }

    /// <summary>While a transport is on its way, its side goes with it rather than standing where it is to arrive.</summary>
    [Fact]
    public void A_side_goes_with_its_transport_instead_of_waiting_where_it_arrives()
    {
        Simulation sim = Transport(0, out _);
        Vector2 arrival = new(sim.BuildObjectives().Goals.OfType<CarryItemGoal>().Single(o => o.Id == 1).X, sim.BuildObjectives().Goals.OfType<CarryItemGoal>().Single(o => o.Id == 1).Y);
        for (int i = 0; i < 8; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, arrival + new Vector2(-4 * (i % 4), 6 * (i / 4)));
        World world = Run(sim, 30 * 15);
        Assert.True(world.Stats.CarriedStays >= 2, $"{world.Stats.CarriedStays} went with it");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>The hack is still the other side's: nobody asks for the shut transport's wheel, and it stays where it is.</summary>
    [Fact]
    public void Nobody_drives_a_transport_that_is_not_hacked()
    {
        Simulation sim = Transport(1, out SandboxVehicles.SimVehicle transport);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(28, 131));
        Vector3 home = transport.Position;
        World world = Run(sim, 30 * 20);
        Assert.Equal(0, world.Stats.CarryDrives);
        Assert.Null(transport.Seats[0]);
        Assert.Equal(home, transport.Position);
    }

    /// <summary>
    /// the three-team mode, three teams: A, B, C are nobody's; team 0 takes A and B,
    /// they and C lock and D opens as team 0's; team 1 takes D from them, and
    /// A, B, C go back to nobody's, D shuts, and team 1 is given its points.
    /// </summary>
    [Fact]
    public void D_opens_for_the_team_holding_two_and_resets_when_taken()
    {
        Simulation sim = new(MapGenerator.Generate(5, 256, buildings: false), 7);
        string file = Temp("""
            { "teams": 3, "objectives": [
                { "id": 0, "name": "A", "x": 60, "y": 60, "z": 0, "owner": 255, "work": 3, "hold": 20, "undo": 3 },
                { "id": 1, "name": "B", "x": 60, "y": 200, "z": 0, "owner": 255, "work": 3, "hold": 20, "undo": 3 },
                { "id": 2, "name": "C", "x": 200, "y": 60, "z": 0, "owner": 255, "work": 3, "hold": 20, "undo": 3 },
                { "id": 3, "name": "D", "x": 128, "y": 128, "z": 0, "owner": 255, "work": 3, "hold": 20, "undo": 3,
                  "opens_with": [0, 1, 2], "opens_when_held": 2, "reset_points": -30 } ],
              "bleed": { "posts": [0, 1, 2], "every": 15, "points": [0, 15, 0, 0], "bleeds": "self", "post_points": { "3": 30 },
                         "lowest_wins": true, "start": [800, 800, 800], "clock": 1200 } }
            """);
        sim.Interacts = new InteractObjectives(file);
        File.Delete(file);
        Assert.Equal(3, sim.TeamCount);
        Assert.Equal(3, sim.BuildManifest().Teams.Ids.Count);
        SimPlayer atA = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(60, 60));
        SimPlayer atB = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(60, 200));
        SimPlayer atD = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(128, 128));
        Assert.True(sim.BuildObjectives().Goals.OfType<PlaceGoal>().Single(o => o.Id == 3 && o is not CaptureZoneGoal).Locked, "D is shut at the start");
        Assert.Empty(sim.BuildObjectives().Goals.OfType<PlaceGoal>().Single(o => o.Id == 3 && o is not CaptureZoneGoal).Requires);
        void Hold(SimPlayer p, int seconds)
        {
            for (int t = 0; t < seconds * Simulation.TickHz; t++)
            {
                p.Held = Simulation.BitInteract;
                sim.Step();
            }
            p.Held = 0;
        }
        atB.Held = Simulation.BitInteract;
        Hold(atA, 25); // both held at once: claimed after 3 s, settled 20 s later
        Assert.Equal((0, 1f), sim.Interacts.StateOf(0));
        Assert.Equal((0, 1f), sim.Interacts.StateOf(1));
        sim.Step();
        PlaceGoal d = sim.BuildObjectives().Goals.OfType<PlaceGoal>().Single(o => o.Id == 3 && o is not CaptureZoneGoal);
        Assert.False(d.Locked);
        Assert.Equal(0, d.OwnerTeam);
        Assert.All(sim.BuildObjectives().Goals.OfType<PlaceGoal>().Where(o => o.Id < 3 && o is not CaptureZoneGoal), o => Assert.True(o.Locked));
        Hold(atD, 25);
        sim.Step();
        Assert.True(sim.BuildObjectives().Goals.OfType<PlaceGoal>().Single(o => o.Id == 3 && o is not CaptureZoneGoal).Locked, "D shut again");
        Assert.All(sim.BuildObjectives().Goals.OfType<PlaceGoal>().Where(o => o.Id < 3 && o is not CaptureZoneGoal), o => Assert.Equal(255, o.OwnerTeam));
        Assert.Contains("taken from its holder 1 times", sim.Interacts.Summary());
        Assert.Contains("points", sim.Interacts.Summary());
    }
}
