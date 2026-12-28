using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Vehicles in a place too narrow for two of them (VehicleRacingModule.Clearing.cs): a corridor between two yards, wide
/// enough for one hull and no more. Hulls are solid to people on foot here, as they are in a game.
/// </summary>
public sealed class NarrowPassTests
{
    private const float West = 60, East = 140, Middle = 50;

    /// <summary>Two yards of 60 by 100 m joined by a walled pass 80 m long.</summary>
    private static GridMap Pass(float wide)
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Box(float x0, float y0, float x1, float y1)
        {
            Vector2[] c = [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];
            Quad(new(c[0], 4), new(c[1], 4), new(c[2], 4), new(c[3], 4));
            for (int k = 0; k < 4; k++)
                Quad(new(c[k], 0), new(c[(k + 1) % 4], 0), new(c[(k + 1) % 4], 4), new(c[k], 4));
        }
        Quad(new(0, 0, 0), new(200, 0, 0), new(200, 100, 0), new(0, 100, 0));
        Box(West, 0, East, Middle - wide / 2);
        Box(West, Middle + wide / 2, East, 100);
        TriangleMesh mesh = new([.. v], [.. t]);
        MapSeed[] seeds = [new(new Vector3(20, 50, 0), 0, 1), new(new Vector3(180, 50, 0), 1, 2)];
        GridMap map = MeshMapBuilder.Build("arena-pass", mesh, [.. seeds], new MeshMapOptions { CellSize = 1f }, out _);
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, [], traversal: null, out _);
        nav.KeepReachable([.. seeds.Select(s => s.Position)]);
        return map.WithNav(nav, [.. seeds.Select(s => new MapPoint(MapPointKind.Spawn, s.Team, s.Id, new(s.Position.X, s.Position.Y), 3, 0))]);
    }

    private static string Placed(int team, float x, float yaw) => FormattableString.Invariant($$"""{ "class": 0, "team": {{team}}, "x": {{x}}, "y": {{Middle}}, "z": 0, "yaw_deg": {{yaw}}, "eye_m": 2.6 }""");

    private static (Simulation Sim, World World) Start(string placed, bool clears, (float X, float Y)[] bots, ulong seed, float postX = 190, float postY = 90, float wide = 6)
    {
        GridMap map = Pass(wide);
        Simulation sim = new(map, 40 + seed);
        string posts = Path.GetTempFileName();
        File.WriteAllText(posts, FormattableString.Invariant($$"""{ "objectives": [ { "id": 0, "name": "Post", "x": {{postX}}, "y": {{postY}}, "z": 0, "radius": 2.5, "owner": 255, "requires": [], "work": 3, "hold": 20, "undo": 3, "retake": true } ] }"""));
        sim.Interacts = new InteractObjectives(posts);
        File.Delete(posts);
        sim.Vehicles = DriveTests.Vehicles(sim, placed);
        sim.Vehicles.SolidOnFoot = true;
        foreach ((float x, float y) in bots)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(x, y));
        TuningProfile tuning = new();
        tuning.Driving.ClearTheWay = clears;
        World world = new(1, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true, Seed = seed, WaitForDriveRoutes = true, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        return (sim, world);
    }

    private static void Play(Simulation sim, World world, float seconds, Action<int>? each = null)
    {
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            each?.Invoke(t);
        }
        Assert.Equal(0, world.Stats.Faults);
    }

    private static void Leave(SandboxVehicles.SimVehicle v, float x, float yaw)
    {
        GroundVehicle m = v.Motion!;
        (m.Position, m.Yaw, m.Speed, m.Polygon) = (new Vector3(x, Middle, 0), yaw, 0, 0);
        (v.Position, v.Yaw) = (m.Position, m.Yaw);
    }

    private static bool InPass(Vector3 p) => p.X > West + 2 && p.X < East - 2;

    /// <summary>
    /// Two vehicles of one side nose to nose in the pass, a driver in each: one backs out, and the pass is clear. Before, both
    /// waited, pushed, gave up and got out, and the two hulls shut it for good.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(1, false)]
    public void Of_two_that_meet_in_a_narrow_pass_one_backs_out(int seed, bool clears)
    {
        (Simulation sim, World world) = Start(Placed(0, 48, 0) + "," + Placed(0, 152, 180), clears, [(48, 53), (152, 47)], (ulong)seed);
        SandboxVehicles.SimVehicle a = sim.Vehicles!.All[0], b = sim.Vehicles.All[1];
        SandboxVehicles.Put(sim.Players[0], a, a.DriverSeat);
        SandboxVehicles.Put(sim.Players[1], b, b.DriverSeat);
        // Each is sent to the other's yard, by its own wheel.
        int both = 0, last = 0;
        string log = "";
        Play(sim, world, 90, t =>
        {
            foreach ((int i, float x) in new[] { (0, 175f), (1, 25f) })
            {
                Agent at = world.Agents.First(k => k.Slot == i);
                if (t == 5 && at.Vehicle.Mode == ControlMode.Drive)
                    world.Vehicles.SendTo(at, new Vector3(x, Middle, 0));
            }
            if (InPass(a.Position) && InPass(b.Position))
                (both, last) = (both + 1, t);
            if (t % 60 == 0)
                log += $"\n{t / 30} a {a.Position.X:F0},{a.Position.Y:F0} v {a.Motion!.Speed:F1} b {b.Position.X:F0},{b.Position.Y:F0} v {b.Motion!.Speed:F1} {string.Join(" ", world.Agents.Select(k => $"{k.Vehicle.Mode}/{k.Vehicle.DrivePhase}/{k.Vehicle.DriveStucks}"))}";
        });
        bool shut = InPass(a.Position) && InPass(b.Position);
        Assert.True(both > 0, "they never met in the pass" + log);
        Assert.True(shut != clears, $"shut {shut}, last both in it at {last / 30} s{log}");
    }

    /// <summary>
    /// The pass as it was found: two hulls left standing in it with nobody at the wheel, and players who came back into the game
    /// between them. One takes a wheel and drives out; before, they stood in there for minutes.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(1, false)]
    public void Nobody_stays_shut_in_between_two_hulls(int seed, bool clears)
    {
        // Driven in from either end and left there.
        (Simulation sim, World world) = Start(Placed(0, 48, 0) + "," + Placed(0, 152, 180), clears, [(97, 50), (100, 51), (103, 49)], (ulong)seed, postX: 128, postY: 50, wide: 4.6f); // the fight is close by: no hull is worth driving for its own sake
        SandboxVehicles.SimVehicle a = sim.Vehicles!.All[0], b = sim.Vehicles.All[1];
        double[] shutFor = new double[3];
        string log = "";
        Play(sim, world, 90, t =>
        {
            if (t < 90)
            {
                // Rolled in over the first three seconds, as the brain sees any vehicle driven, and left there: no room beside them for anyone.
                float into = Math.Min(1f, t / 80f);
                Leave(a, 48 + 42 * into, 0);
                Leave(b, 152 - 42 * into, MathF.PI);
                for (int i = 0; i < 3; i++)
                    sim.Players[i].Position = new Vector2(97 + 3 * i, 49.5f + 0.5f * i);
                return;
            }
            if (t % 90 == 0) log += $"\n{t / 30} a {a.Position.X:F0} b {b.Position.X:F0} | " + string.Join("; ", world.Agents.Select(k => $"{sim.Players[k.Slot].Position.X:F0},{sim.Players[k.Slot].Position.Y:F0} {k.Vehicle.Mode}/{k.Goal}/{k.Vehicle.DrivePhase} rnd {k.Nav.HullWayUntil > 0}"));
            for (int i = 0; i < 3; i++)
                if (sim.Players[i].Vehicle is null && sim.Players[i].Position.X > a.Position.X && sim.Players[i].Position.X < b.Position.X && b.Position.X - a.Position.X < 24)
                    shutFor[i] += 1 / 30.0;
        });
        string found = $"shut in {string.Join(", ", shutFor.Select(s => $"{s:F0} s"))}; hulls at {a.Position.X:F0} and {b.Position.X:F0}; {world.Stats.ShutInByHulls} looks, {world.Stats.DriveBackOuts} backed out{log}";
        if (clears)
            Assert.True(shutFor.Max() < 30, found);
        else
            Assert.True(shutFor.Max() > 60, found);
    }

    /// <summary>A hull across the way with room at its end: a player on foot walks round it. Its route knows of no hulls.</summary>
    [Fact]
    public void A_player_on_foot_walks_round_a_hull_in_its_way()
    {
        (Simulation sim, World world) = Start(Placed(1, 30, 90), true, [(20, 50)], 1);
        double passed = double.NaN;
        Play(sim, world, 60, t =>
        {
            if (double.IsNaN(passed) && sim.Players[0].Position.X > 40)
                passed = t / 30.0;
        });
        Assert.True(passed < 40, $"by it after {passed:F0} s, {world.Stats.WaysRoundHulls} ways round looked for");
    }

    /// <summary>
    /// A parked hull across the way, straight or at a slant: it is seen coming and walked round, and nobody is first held up
    /// against it (nine in ten of the reference game's stuck bots stood at one, 2026-12-28).
    /// </summary>
    [Theory]
    [InlineData(90)]
    [InlineData(45)]
    [InlineData(20)]
    public void A_parked_hull_ahead_is_walked_round_before_it_stops_anybody(float yaw)
    {
        (int stuck, int by) = Walkers(yaw, minds: true);
        (int stuckBefore, _) = Walkers(yaw, minds: false);
        TestContext.Current.SendDiagnosticMessage($"yaw {yaw}: stuck {stuckBefore} -> {stuck}, {by} of 6 by");
        Assert.Equal(6, by);
        Assert.True(stuck <= 1 && stuck <= stuckBefore, $"stuck {stuckBefore} times -> {stuck}");
    }

    private static (int Stuck, int By) Walkers(float yaw, bool minds)
    {
        int stuck = 0, by = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            (Simulation sim, World world) = Start(Placed(1, 30, yaw), true, [(18, 47 + seed)], seed);
            world.Tuning.Navigation.MindsHulls = minds;
            bool passed = false;
            Play(sim, world, 25, _ => passed |= sim.Players[0].Position.X > 40);
            stuck += (int)world.Stats.StuckEvents;
            by += passed ? 1 : 0;
        }
        return (stuck, by);
    }
}
