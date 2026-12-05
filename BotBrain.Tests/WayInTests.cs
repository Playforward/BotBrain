using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Attackers come at an objective by several ways, not in one file.</summary>
public sealed class WayInTests
{
    /// <summary>
    /// A 160 m field, the attackers' spawns on the west edge, the objective
    /// 112 m east of them. Sixteen attackers and nobody to stop them: from
    /// 25 to 100 m out, the bearing each one comes in on (from the
    /// objective, in 30-degree sectors) and whether it is walking in a
    /// teammate's footsteps (one 1.5-8 m straight ahead going the same way:
    /// tools/approach-measures.py's "in file").
    /// </summary>
    [Fact]
    public void Attackers_spread_over_several_ways_in_and_do_not_walk_in_file()
    {
        const int size = 160;
        int samples = 0, inFile = 0;
        int[] sectors = new int[12];
        for (ulong seed = 1; seed <= 3; seed++)
        {
            byte[] blocked = new byte[size * size];
            for (int i = 0; i < size; i++)
                blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
            List<MapPoint> points = [];
            for (int i = 0; i < 4; i++)
            {
                points.Add(new MapPoint(MapPointKind.Spawn, 0, i, new Vector2(8, 70 + i * 6), 2));
                points.Add(new MapPoint(MapPointKind.Spawn, 1, 10 + i, new Vector2(150, 70 + i * 6), 2));
            }
            string file = Path.Combine(Path.GetTempPath(), $"bb-wayin-{Environment.ProcessId}-{seed}.json");
            File.WriteAllText(file, """
                { "objectives": [ { "id": 0, "name": "C", "x": 120, "y": 80, "z": 0, "owner": 1, "work": 3.5, "hold": 45, "undo": 2.5 } ] }
                """);
            Simulation sim = new(new GridMap("ways-in", size, size, 1f, blocked, points), seed) { Interacts = new InteractObjectives(file) };
            File.Delete(file);
            for (int i = 0; i < 16; i++)
                sim.AddPlayer(PlayerKind.Bot, 0);
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetObjectives(sim.BuildObjectives());
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            Vector2 c = new(120, 80);
            Dictionary<SimPlayer, Vector2> last = [];
            for (int t = 0; t < 60 * Simulation.TickHz; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);
                if (t % Simulation.TickHz != 0)
                    continue;
                // Once a second: who is on the way in, and which way it is heading.
                Dictionary<SimPlayer, (Vector2 At, Vector2 Heading)> wayIn = [];
                foreach (SimPlayer p in sim.Players)
                {
                    if (!p.Alive)
                        continue;
                    if (last.TryGetValue(p, out Vector2 before))
                    {
                        Vector2 step = p.Position - before;
                        float at = Vector2.Distance(p.Position, c);
                        if (step.Length() > 1.5f && at is >= 25f and <= 100f && at < Vector2.Distance(before, c))
                            wayIn[p] = (p.Position, Vector2.Normalize(step));
                    }
                    last[p] = p.Position;
                }
                foreach (var (p, (at, heading)) in wayIn)
                {
                    samples++;
                    Vector2 from = at - c;
                    sectors[(int)((MathF.Atan2(from.Y, from.X) * 180f / MathF.PI + 360f) % 360f / 30f) % 12]++;
                    foreach (var (q, (at2, heading2)) in wayIn)
                    {
                        if (q == p)
                            continue;
                        Vector2 ahead = at2 - at;
                        float d = ahead.Length();
                        if (d is >= 1.5f and <= 8f && Vector2.Dot(ahead / d, heading) > MathF.Cos(MathF.PI / 6)
                            && Vector2.Dot(heading, heading2) > MathF.Cos(MathF.PI / 4))
                        {
                            inFile++;
                            break;
                        }
                    }
                }
            }
        }
        float busiest = sectors.Max() / (float)Math.Max(1, samples);
        float following = inFile / (float)Math.Max(1, samples);
        string text = $"{samples} approach seconds; busiest 30-degree sector {busiest:P0}, sectors {string.Join(" ", sectors)}; in file {following:P0}";
        Assert.True(samples >= 200, text);
        Assert.True(busiest < 0.6f, text);
        Assert.True(following < 0.2f, text);
    }
}
