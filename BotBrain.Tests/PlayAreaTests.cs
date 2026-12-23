using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Each side keeps to its own ground (Manifest.PlayAreas, World.PlayAreas.cs).</summary>
public sealed class PlayAreaTests
{
    /// <summary>An open floor 200 by 100 m.</summary>
    private static readonly GridMap Field = MakeField();

    private static GridMap MakeField()
    {
        List<Vector3> v = [];
        List<int> t = [];
        for (int x = 0; x < 200; x += 10)
            for (int y = 0; y < 100; y += 10)
            {
                int at = v.Count;
                v.AddRange([new(x, y, 0), new(x + 10, y, 0), new(x + 10, y + 10, 0), new(x, y + 10, 0)]);
                t.AddRange([at, at + 1, at + 2, at, at + 2, at + 3]);
            }
        TriangleMesh mesh = new([.. v], [.. t]);
        return MeshMapBuilder.Build("open", mesh, [new MapSeed(new(15, 20, 0.5f), 0, 1), new MapSeed(new(185, 20, 0.5f), 1, 1)],
            new MeshMapOptions { CellSize = 2f }, out _).WithNav(NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _));
    }

    /// <summary>The whole floor with a notch let into it from below, 80-120 across and up to 70: the straight way from left to right crosses it.</summary>
    private static readonly PlayArea Notched = new([new(1, 1), new(80, 1), new(80, 70), new(120, 70), new(120, 1), new(199, 1), new(199, 99), new(1, 99)]);

    [Fact]
    public void An_outline_knows_its_inside_and_turns_a_step_along_its_border()
    {
        Assert.True(Notched.Inside(new(40, 20)));
        Assert.False(Notched.Inside(new(100, 20)));
        Assert.True(Notched.Leaves(new(70, 20), new(130, 20)));   // inside at both ends, out on the way
        Assert.False(Notched.Leaves(new(70, 80), new(130, 80)));
        Assert.False(Notched.Leaves(new(100, 20), new(70, 20)));  // from outside: free to come back
        Vector2 slid = PlayArea.Slide(Notched.Outline, new(79.9f, 20), new(80.1f, 20.2f));
        Assert.True(Notched.Inside(slid) && slid.Y > 20.1f && MathF.Abs(slid.X - 79.9f) < 0.01f, $"{slid}");
        Assert.Equal(new Vector2(79.5f, 20), Notched.PullInside(new(85, 20)));
        // Both ends inside and the notch between: round its two corners. One clipped: round that one.
        List<Vector2> both = Notched.Round(new(75, 60), new(125, 60)), one = Notched.Round(new(75, 66), new(110, 74));
        Assert.Equal(2, both.Count);
        Assert.True(Vector2.Distance(both[0], new(80, 70)) < 1.2f && Vector2.Distance(both[1], new(120, 70)) < 1.2f, string.Join(" ", both));
        Assert.True(Vector2.Distance(Assert.Single(one), new(80, 70)) < 1f, $"{one[0]}");
        Assert.All(both.Concat(one), p => Assert.True(Notched.Inside(p)));
        Assert.Empty(Notched.Round(new(30, 80), new(170, 80)));
    }

    [Fact]
    public void A_side_plans_round_ground_it_may_not_enter_and_the_other_straight_across()
    {
        NavOverlay overlay = new(Field);
        overlay.SetPlayAreas(new Dictionary<int, PlayArea> { [0] = Notched, [1] = new([new(-5, -5), new(205, -5), new(205, 105), new(-5, 105)]) });
        Assert.Equal([0], overlay.Sides); // the other side's ground is the whole map: nothing of its own to keep
        Vector3 from = new(30, 20, 0), to = new(170, 20, 0);
        List<Vector3> way = [];
        Assert.True(Field.Nav!.FindPath(from, to, way, TestContext.Current.CancellationToken, overlay.SnapshotFor(1)));
        Assert.Single(way);
        Assert.True(Field.Nav.FindPath(from, to, way, TestContext.Current.CancellationToken, overlay.SnapshotFor(0)));
        Assert.All(way, c => Assert.True(Notched.Inside(new(c.X, c.Y)), $"corner {c}"));
        Assert.Contains(way, c => c.Y > 65);

        FlowField field = Field.BuildFlowField(to, overlay.SnapshotFor(0)), shared = Field.BuildFlowField(to, overlay.SnapshotFor(1));
        Assert.InRange(shared.DistanceFrom(from), 135f, 160f);
        Assert.True(field.DistanceFrom(from) > 165f, $"{field.DistanceFrom(from)}");
        // Someone outside finds the way back in, and no way leads through there.
        Assert.True(float.IsFinite(field.DistanceFrom(new Vector3(100, 40, 0))));
        Assert.False(Field.BuildFlowField(new Vector3(100, 20, 0), overlay.SnapshotFor(0)).DistanceFrom(from) < 1000f);
    }

    /// <summary>
    /// Bots held to a notched ground go round the notch to their objective when the brain is told of it, and push at it
    /// when not (live 2026-12-22: up to 18 minutes).
    /// </summary>
    [Fact]
    public void Bots_told_of_their_ground_walk_round_what_they_cannot_enter()
    {
        (int across, float pushing) = Cross(told: true);
        (int before, float pushed) = Cross(told: false);
        Assert.True(pushed > 10f, $"only {pushed:F1} s at the border untold: the test shows nothing");
        Assert.True(pushing < 4f, $"{pushing:F1} s at the border");
        Assert.True(across >= 3 && across >= before, $"{across} of 8 got across, {before} untold");
    }

    private static (int Across, float PushingS) Cross(bool told)
    {
        Simulation sim = new(Field, 5) { PlayAreasUntold = !told };
        sim.PlayAreas[0] = Notched;
        for (int i = 0; i < 8; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20 + 3 * i, 12 + 2 * (i % 3)), 0);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5, WaitForDriveRoutes = true });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        world.SetObjectives(new ObjectivesMessage { Objectives = [new ObjectiveInfo { Id = 0, Primitive = "interact", X = 180, Y = 15, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }] });
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        HashSet<int> across = [];
        for (int t = 0; t < 70 * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            for (int i = 0; i < 8; i++)
            {
                Vector2 at = new(observe.Entities[i].X, observe.Entities[i].Y);
                Assert.True(Notched.Inside(at), $"bot {i} at {at}");
                if (at.X > 125)
                    across.Add(i);
            }
        }
        world.Close();
        return (across.Count, sim.BorderTicks / (float)Simulation.TickHz);
    }

    /// <summary>An objective a side guards from across its border: its bots hold the nearest ground they can walk to, and neither push at the border nor stand about at home.</summary>
    [Fact]
    public void An_objective_outside_a_sides_ground_is_held_from_the_border()
    {
        Simulation sim = new(Field, 5);
        PlayArea right = new([new(110, 1), new(199, 1), new(199, 99), new(110, 99)]);
        sim.PlayAreas[1] = right;
        for (int i = 0; i < 6; i++)
            sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(180 - 3 * i, 20 + 8 * i), 0);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5, WaitForDriveRoutes = true });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        world.SetObjectives(new ObjectivesMessage { Objectives = [new ObjectiveInfo { Id = 0, Primitive = "interact", X = 60, Y = 50, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }] });
        FlowField to = world.SiteFlow(0, 1);
        Assert.True(right.Inside(to.Target) && Vector2.Distance(to.Target, new(110, 50)) < 12f, $"{to.Target}");
        ObserveFrame observe = new();
        ActFrame act = new();
        float near = 0, total = 0;
        for (int t = 0; t < 60 * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            if (t > 35 * Simulation.TickHz)
                foreach (Agent a in world.Agents.Where(a => a.Site == 0 && a.Goal == Goal.Objective))
                {
                    total++;
                    near += Vector2.Distance(new(observe.Entities[a.EntityIndex].X, observe.Entities[a.EntityIndex].Y), to.Target) < 45f ? 1 : 0;
                }
        }
        world.Close();
        Assert.True(total > 0 && near > 0.7f * total, $"{near} of {total}");
        Assert.True(sim.BorderTicks < 2 * Simulation.TickHz, $"{sim.BorderTicks} ticks at the border");
    }

    /// <summary>A game that says nothing of play areas gets the manifest it always did.</summary>
    [Fact]
    public void The_field_is_additive_and_survives_the_wire()
    {
        Assert.DoesNotContain("play_areas", System.Text.Encoding.UTF8.GetString(Json.Encode(new Manifest())));
        Manifest read = Json.Decode<Manifest>(Json.Encode(new Manifest { PlayAreas = [new PlayAreaSpec { Team = 2, Outline = [[1.5f, 2], [3, 4], [5, 6.25f]] }] }))!;
        Assert.Equal(2, Assert.Single(read.PlayAreas!).Team);
        Assert.Equal([5, 6.25f], read.PlayAreas![0].Outline[2]);
    }
}
