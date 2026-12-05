using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>the feet in a fight do not run into what they cannot cross.</summary>
public sealed class FightFootworkTests
{
    /// <summary>
    /// A 40 x 60 m yard split by a low wall along row 30 (x 4-38), with a
    /// pocket on its north side (x 19-21, y 31-33, walled at x 18 and 22): no
    /// step crosses the walls, sight does (the level's triangles hold nothing
    /// that tall: one far-off triangle). The way round is at the west end.
    /// </summary>
    private static GridMap LowWall()
    {
        const int width = 40, height = 60;
        byte[] blocked = new byte[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                blocked[y * width + x] = (byte)(x == 0 || y == 0 || x == width - 1 || y == height - 1
                    || (y == 30 && x >= 4) || (x is 18 or 22 && y is > 30 and < 34) ? 1 : 0);
        List<MapPoint> points =
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(20, 50), 2),
            new(MapPointKind.Spawn, 1, 1, new Vector2(20, 10), 2),
        ];
        // Places to roam to, along both sides of the wall.
        int id = 10;
        foreach (Vector2 p in (Vector2[])[new(12, 33), new(28, 33), new(20, 36), new(12, 27), new(28, 27), new(20, 24)])
            points.Add(new MapPoint(MapPointKind.Interest, 255, id++, p, 3));
        TriangleMesh mesh = new([new Vector3(-100, -100, -10), new Vector3(-99, -100, -10), new Vector3(-100, -99, -10)], [0, 1, 2]);
        return new GridMap("low-wall", width, height, 1f, blocked, points, mesh: mesh);
    }

    [Fact]
    public void A_fighting_bot_does_not_push_into_a_low_wall_it_can_see_over()
    {
        int engage = 0, wedged = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            Simulation sim = new(LowWall(), seed);
            // Two bots, one each side, 22 m apart: whoever wants to fight
            // closer than that walks into the wall. The north one starts in
            // the pocket, where sliding along the wall soon meets a corner.
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: -MathF.PI / 2);
            sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(20, 10), yaw: MathF.PI / 2);
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetObjectives(sim.BuildObjectives());
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            int n = sim.Players.Count;
            Vector2[] last = [.. sim.Players.Select(p => p.Position)];
            float[] path = new float[n], stick = new float[n];
            int[] frames = new int[n], fighting = new int[n];
            for (int t = 0; t < 30 * Simulation.TickHz; t++)
            {
                sim.Step();
                foreach (SimPlayer p in sim.Players)
                    p.Health = 100; // nobody dies: the fight goes on for the whole run
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);
                for (int i = 0; i < n; i++)
                {
                    SimPlayer p = sim.Players[i];
                    if (!p.Alive)
                    {
                        path[i] = stick[i] = frames[i] = fighting[i] = 0;
                        last[i] = p.Position;
                        continue;
                    }
                    path[i] += Vector2.Distance(p.Position, last[i]);
                    last[i] = p.Position;
                    stick[i] += MathF.Min(1f, new Vector2(p.MoveX, p.MoveY).Length());
                    fighting[i] += world.Agents.First(a => a.Slot == p.Slot).Goal == Goal.Engage ? 1 : 0;
                    if (++frames[i] < Simulation.TickHz)
                        continue;
                    if (fighting[i] == frames[i])
                    {
                        engage++;
                        if (stick[i] / frames[i] > 0.3f && path[i] < 0.5f)
                            wedged++;
                    }
                    path[i] = stick[i] = frames[i] = fighting[i] = 0;
                }
            }
        }
        Assert.True(engage >= 30, $"only {engage} fight seconds over the seeds");
        // Before: 22 of 348 fight seconds (6%) wedged in the
        // pocket's corners; after: none.
        Assert.True(wedged <= engage / 50, $"{wedged} of {engage} fight seconds pushing into the wall without moving");
    }
}
