using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// A1 and Smoke as a Darien match
/// showed it going wrong. Bots blind inside their own clouds at a console,
/// an enemy 2.5 m away, for minutes; and clouds thrown onto the objectives
/// over and over.
/// </summary>
public sealed class SmokeTests
{
    private const string Kits = """
        { "regen": false,
          "items": [
            { "id": 13, "class": "thrown", "use": "throw", "effects": ["smoke"], "count": 2, "fuse_s": 2, "throw_ms": 20, "loft_deg": 10, "area_m": 8, "effect_s": 30 } ],
          "loadouts": [ { "label": "smoke", "items": [1, 13] } ] }
        """;

    private static SandboxGear Gear()
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-smoke-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, Kits);
        SandboxGear gear = new(file);
        File.Delete(file);
        return gear;
    }

    private static World Run(Simulation sim, int ticks, Action<Simulation, World>? eachTick = null)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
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

    /// <summary>
    /// Inside a cloud, an enemy at arm's length (2.5 m, as at Darien's
    /// console) is still seen and fought. Before, the cloud walled off every
    /// line that passed it, and the bot never saw him.
    /// </summary>
    [Fact]
    public void A_bot_inside_smoke_sees_and_fights_an_enemy_at_arms_length()
    {
        int fought = 0;
        for (ulong seed = 1; seed <= 4; seed++)
        {
            SandboxGear gear = Gear();
            Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), seed) { Gear = gear };
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 30), yaw: 0);
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(32.5f, 30));
            gear.Areas.Add(new SandboxGear.SimArea { Id = 80000, Spec = gear.Item(13)!, By = enemy, At = new Vector3(31, 30, sim.Map.GroundAt(new Vector2(31, 30))), Until = 30f });
            Run(sim, 6 * Simulation.TickHz, (s, _) =>
            {
                enemy.Health = 100;
                enemy.Alive = true;
                enemy.Position = new Vector2(32.5f, 30);
            });
            fought += bot.Shots > 0 ? 1 : 0;
        }
        Assert.True(fought == 4, $"fought the enemy 2.5 m away in smoke in {fought} of 4");
    }

    /// <summary>
    /// A cloud thins the view rather than walling it off. A line through
    /// the edge of a cloud (a metre or two of smoke) still shows someone; a
    /// line through its middle (16 m of it) does not; arm's length always does.
    /// </summary>
    [Fact]
    public void Smoke_thins_sight_by_how_much_of_it_the_line_crosses()
    {
        Vector3 c = new(0, 0, 1);
        Assert.Equal(16f, WorldContext.Chord(new Vector3(-20, 0, 1), new Vector3(20, 0, 1), c, 8f), 2);
        float edge = WorldContext.Chord(new Vector3(-20, 7.5f, 1), new Vector3(20, 7.5f, 1), c, 8f);
        Assert.InRange(edge, 5f, 6f);
        float clip = WorldContext.Chord(new Vector3(-20, 7.9f, 1), new Vector3(20, 7.9f, 1), c, 8f);
        Assert.InRange(clip, 0.5f, WorldContext.SmokeOpaque * 0.5f);
        Assert.Equal(0f, WorldContext.Chord(new Vector3(-20, 9f, 1), new Vector3(20, 9f, 1), c, 8f));
        Assert.Equal(4f, WorldContext.Chord(new Vector3(4, 0, 1), new Vector3(12, 0, 1), c, 8f), 2); // from inside, out
        Assert.True(WorldContext.SmokeSeeThrough >= 2.5f, "an enemy at Darien's console distance must be seen in smoke");
    }

    /// <summary>
    /// Attackers crossing open ground to an objective a defender watches,
    /// and fires from,
    /// may smoke the way, but the cloud goes between them and him, near the
    /// thrower, never onto the objective, and never onto smoke already
    /// there. Before, smoke went 70% of the way to the objective whenever
    /// there was shooting there, so both sides kept a cloud on it.
    /// </summary>
    [Fact]
    public void Attackers_smoke_their_crossing_not_the_objective_and_never_onto_a_cloud()
    {
        const int size = 120;
        Vector2 objective = new(95, 60);
        int clouds = 0, onObjective = 0, onCloud = 0;
        for (ulong seed = 1; seed <= 4; seed++)
        {
            byte[] blocked = new byte[size * size];
            for (int i = 0; i < size; i++)
                blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
            List<MapPoint> points = [new(MapPointKind.Spawn, 0, 0, new Vector2(15, 60), 3), new(MapPointKind.Spawn, 1, 1, new Vector2(110, 60), 2)];
            string file = Path.Combine(Path.GetTempPath(), $"bb-smokeobj-{Environment.ProcessId}-{seed}.json");
            File.WriteAllText(file, """
                { "objectives": [ { "id": 0, "name": "A", "x": 95, "y": 60, "z": 0, "owner": 1, "work": 3.5, "hold": 45, "undo": 2.5 } ] }
                """);
            SandboxGear gear = Gear();
            Simulation sim = new(new GridMap("crossing", size, size, 1f, blocked, points), seed) { Gear = gear, Interacts = new InteractObjectives(file) };
            File.Delete(file);
            for (int i = 0; i < 6; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(15, 52 + 3 * i), yaw: 0);
            // A defender standing by the objective, in the open, watching them come.
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(100, 60));
            List<(Vector3 At, float From, float Until)> seen = [];
            HashSet<uint> counted = [];
            Run(sim, 40 * Simulation.TickHz, (s, _) =>
            {
                watcher.Health = 100;
                watcher.Alive = true;
                watcher.Position = new Vector2(100, 60);
                // He keeps firing toward them, once a second (no bullets: the shots only tell the brain where the fire is).
                SimPlayer? target = s.Players.Where(p => p.Team == 0 && p.Alive).OrderBy(p => Vector2.Distance(p.Position, watcher.Position)).FirstOrDefault();
                if (target is not null && s.Tick % Simulation.TickHz == 0)
                {
                    watcher.Yaw = MathF.Atan2(target.Position.Y - 60, target.Position.X - 100);
                    s.Events.Add(new EventRecord { Kind = EventKind.Shot, A = watcher.Id, X = 100, Y = 60, Z = watcher.Z + Simulation.Eye });
                }
                float now = s.Tick / (float)Simulation.TickHz;
                foreach (SandboxGear.SimArea area in gear.Areas)
                {
                    if (area.Mine || !counted.Add(area.Id))
                        continue;
                    clouds++;
                    if (Vector2.Distance(new Vector2(area.At.X, area.At.Y), objective) < 8f)
                        onObjective++;
                    // Another cloud still up, close enough that the two overlap by most of one.
                    if (seen.Any(o => o.Until > now && Vector2.Distance(new Vector2(o.At.X, o.At.Y), new Vector2(area.At.X, area.At.Y)) < 6f))
                        onCloud++;
                    seen.Add((area.At, now, area.Until));
                }
            });
        }
        string text = $"{clouds} clouds; {onObjective} within 8 m of the objective; {onCloud} on top of another";
        Assert.True(clouds >= 2, text);
        Assert.True(onObjective == 0, text);
        Assert.True(onCloud == 0, text);
    }
}
