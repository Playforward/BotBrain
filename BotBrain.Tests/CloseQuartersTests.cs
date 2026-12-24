using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// in every live recording, bots with an
/// enemy within 15 m saw no one 70-97% of the time, and within 5 m 95%. With
/// no smoke, the cause is the field of view: nothing told a bot of someone
/// beside or behind it, or of an enemy working the console it guarded.
/// </summary>
public sealed class CloseQuartersTests
{
    private static World Run(Simulation sim, int ticks, Action<Simulation, World> eachTick)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
        {
            sim.Step();
            eachTick(sim, world); // after the step, so what it sets is what the brain is told
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        return world;
    }

    /// <summary>How long until the bot has the enemy as a Visible track, seconds, or null if never within the run.</summary>
    private static float? FirstSeen(Simulation sim, World world, SimPlayer enemy, ref float? seen)
    {
        if (seen is null && world.Agents[0].Perception.Tracks.Any(k => k.State == TrackState.Visible && k.Entity == enemy.Id))
            seen = sim.Tick / (float)Simulation.TickHz;
        return seen;
    }

    /// <summary>
    /// An enemy moving about 3.5 m behind a bot is heard and noticed
    /// within a couple of seconds, and one standing still 1.2 m behind is
    /// bumped into. Before, anything behind and beyond 3 m was invisible,
    /// and anything behind closer took the field of view's edge term (up to
    /// about fifty times the reaction time).
    /// </summary>
    [Fact]
    public void An_enemy_close_behind_is_noticed_by_sound_or_touch()
    {
        int heard = 0, bumped = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            foreach (bool moving in new[] { true, false })
            {
                Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), seed);
                SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 30), yaw: 0);
                Vector2 behind = moving ? new Vector2(26.5f, 30) : new Vector2(28.8f, 30);
                SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, behind);
                float? seen = null;
                Run(sim, 4 * Simulation.TickHz, (s, w) =>
                {
                    enemy.Health = 100;
                    enemy.Alive = true;
                    // Stepping side to side (or standing still), right behind it.
                    float t = s.Tick / (float)Simulation.TickHz;
                    enemy.Position = behind + (moving ? new Vector2(0, 1.2f * MathF.Sin(2.5f * t)) : default);
                    enemy.Velocity = moving ? new Vector2(0, 3f * MathF.Cos(2.5f * t)) : default;
                    FirstSeen(s, w, enemy, ref seen);
                });
                if (seen is float at && at < 3f)
                {
                    if (moving)
                        heard++;
                    else
                        bumped++;
                }
            }
        }
        Assert.True(heard >= 5, $"a moving enemy 3.5 m behind noticed within 3 s in {heard} of 6");
        Assert.True(bumped >= 5, $"a still enemy 1.2 m behind noticed within 3 s in {bumped} of 6");
    }

    /// <summary>
    /// A guard 12 m from its objective, facing away from it along a way
    /// in, notices an enemy standing at the console within a couple of
    /// seconds. Before, it saw him only if a glance happened to go that way.
    /// </summary>
    [Fact]
    public void A_guard_notices_an_enemy_at_its_objective_whichever_way_it_faces()
    {
        const int size = 100;
        int noticed = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            byte[] blocked = new byte[size * size];
            for (int i = 0; i < size; i++)
                blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
            List<MapPoint> points = [new(MapPointKind.Spawn, 0, 0, new Vector2(10, 50), 2), new(MapPointKind.Spawn, 1, 1, new Vector2(90, 50), 2)];
            string file = Path.Combine(Path.GetTempPath(), $"bb-guard-{Environment.ProcessId}-{seed}.json");
            File.WriteAllText(file, """
                { "objectives": [ { "id": 0, "name": "A", "x": 48, "y": 50, "z": 0, "owner": 1, "work": 3.5, "hold": 45, "undo": 2.5 } ] }
                """);
            Simulation sim = new(new GridMap("guard", size, size, 1f, blocked, points), seed) { Interacts = new InteractObjectives(file) };
            File.Delete(file);
            SimPlayer guard = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(60, 50), yaw: 0);
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(48.5f, 50));
            float? seen = null;
            Run(sim, 4 * Simulation.TickHz, (s, w) =>
            {
                enemy.Health = 100;
                enemy.Alive = true;
                enemy.Position = new Vector2(48.5f, 50);
                enemy.Velocity = default;
                // Facing away from it for the first second, as a guard looking out along a way in.
                if (s.Tick < Simulation.TickHz)
                    guard.Yaw = 0;
                FirstSeen(s, w, enemy, ref seen);
            });
            if (seen is float at && at < 3f)
                noticed++;
        }
        Assert.True(noticed >= 5, $"an enemy at the objective behind the guard noticed within 3 s in {noticed} of 6");
    }
}
