using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Everybody's own way across the map, and the line before the objective (NavigationSystem.Routes.cs).</summary>
public sealed class RoutesTests
{
    /// <summary>A flat floor 300 by 160 m with rows of blocks on it, so that there are many ways across.</summary>
    private static readonly GridMap Field = MakeField();

    private static GridMap MakeField(bool shutIn = false, MapSeed[]? spawns = null)
    {
        List<Vector3> v = [];
        List<int> t = [];
        const int cell = 10;
        for (int x = 0; x < 300; x += cell)
            for (int y = 0; y < 160; y += cell)
            {
                if (x is >= 60 and < 250 && x / cell % 3 == 0 && y / cell % 3 != 0)
                    continue; // a hole: nothing to walk on
                int at = v.Count;
                v.AddRange([new(x, y, 0), new(x + cell, y, 0), new(x + cell, y + cell, 0), new(x, y + cell, 0)]);
                t.AddRange([at, at + 1, at + 2, at, at + 2, at + 3]);
            }
        if (shutIn)
        {
            // A small floor in the middle of the hole at (90-100, 10-30), joined to nothing: a bunker's own, inside its walls.
            int at = v.Count;
            v.AddRange([new(93, 18, 0), new(97, 18, 0), new(97, 22, 0), new(93, 22, 0)]);
            t.AddRange([at, at + 1, at + 2, at, at + 2, at + 3]);
        }
        TriangleMesh mesh = new([.. v], [.. t]);
        return MeshMapBuilder.Build("field", mesh, spawns ?? [new MapSeed(new(20, 80, 0.5f), 0, 1), new MapSeed(new(285, 80, 0.5f), 1, 1)],
            new MeshMapOptions { CellSize = 2f }, out _).WithNav(NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _));
    }

    private static InteractTargetGoal Bunker(int id, float y, float integrity = 1f) => new()
    {
        Id = id, Tool = "repair", X = 145, Y = y, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = integrity, Value = 0.9f,
    };

    private static (World World, List<Vector2>[] Trails) Walk(bool on, float seconds, bool bunkers, int bots = 14, Action<World, int, ObserveFrame>? each = null, ulong seed = 19)
    {
        Simulation sim = new(Field, 11);
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(12 + 2 * (i % 7), 76 + 4 * (i / 7)), 0);
        TuningProfile tuning = new();
        tuning.Individuality.Routes.Enabled = on;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning, WaitForDriveRoutes = true });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        List<GoalSpec> objectives = [new InteractTargetGoal { Id = 0, X = 280, Y = 80, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }];
        if (bunkers)
            objectives.AddRange([Bunker(1, 45), Bunker(2, 105)]);
        world.SetGoals(new GoalsMessage { Goals = [.. objectives] });
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        List<Vector2>[] trails = [.. Enumerable.Range(0, bots).Select(_ => new List<Vector2>())];
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            each?.Invoke(world, t, observe);
            for (int i = 0; i < bots; i++)
                trails[i].Add(new Vector2(observe.Entities[i].X, observe.Entities[i].Y));
        }
        world.Close();
        return (world, trails);
    }

    /// <summary>The ids of the structures side 0 fights at before an objective of side 1 at (145, 15).</summary>
    private static int[] LineBefore(GridMap map, params InteractTargetGoal[] structures)
    {
        World world = new(1, new Simulation(map, 1).BuildManifest(), map, new BrainOptions { Seed = 1 });
        world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 145, Y = 15, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }, .. structures] });
        int[] line = [.. world.Shooter.FirstLineOf(0, 0).Select(i => structures[i].Id)];
        world.Close();
        return line;
    }

    /// <summary>
    /// What is worth as much as a bunker is not always in front of the objective: another game's may be a generator behind
    /// it. Only what lies on the attackers' way there from where they spawn is fought for first.
    /// </summary>
    [Fact]
    public void The_line_before_an_objective_is_what_lies_on_the_attackers_way_to_it()
    {
        static InteractTargetGoal At(int id, float x, float y)
        {
            InteractTargetGoal o = Bunker(id, y);
            o.X = x;
            return o;
        }
        // Side 0 spawns at (20, 80). All three stand 50 m or more from the objective; the third is 90 m off the straight way.
        InteractTargetGoal forward = At(1, 105, 45), rear = At(2, 195, 20), aside = At(3, 115, 132);
        Assert.Equal([1], LineBefore(Field, forward, rear, aside));
        Assert.Equal([1], LineBefore(Field, forward, rear));
        Assert.Empty(LineBefore(Field, rear));
        Assert.Empty(LineBefore(Field, aside));

        // A second spawn beside the objective, already past the line, does not hide the line from those who come the long way.
        MapSeed far = new(new(20, 80, 0.5f), 0, 1), close = new(new(165, 35, 0.5f), 0, 1), theirs = new(new(285, 80, 0.5f), 1, 1);
        Assert.Equal([1], LineBefore(MakeField(spawns: [far, close, theirs]), forward, rear));
        // Where the attackers come from is not known: whatever stands well out, as before.
        Assert.Equal([1, 2], LineBefore(MakeField(spawns: [theirs]), forward, rear));
    }

    /// <summary>
    /// A structure whose own floor is shut in (a bunker's, inside its walls) is worked from the open ground
    /// round it, within reach. Live and simulated until 2026-12-22 every walk to one failed: none was ever rebuilt.
    /// </summary>
    [Fact]
    public void A_structure_with_a_shut_in_floor_is_worked_from_outside_it()
    {
        Simulation sim = new(MakeField(shutIn: true), 3);
        for (int i = 0; i < 6; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i < 3 ? 1 : 0), new Vector2(i < 3 ? 200 : 20, 76 + 4 * i), 0);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { Seed = 3 });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        InteractTargetGoal shut = Bunker(1, 20, 0f), open = Bunker(2, 105, 0f);
        (shut.X, shut.Radius, open.Radius) = (95, 9, 9);
        world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 280, Y = 80, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }, shut, open] });
        FlowField from = sim.Map.BuildFlowField(new Vector3(200, 85, 0));
        for (int slot = 0; slot < 6; slot++)
        {
            Vector3 at = world.Shooter.WorkPlaceById(slot, 1), other = world.Shooter.WorkPlaceById(slot, 2);
            Assert.True(float.IsFinite(from.DistanceFrom(at)), $"slot {slot}: no way to {at}");
            Assert.InRange(Vector2.Distance(new Vector2(at.X, at.Y), new Vector2(95, 20)), 4f, 9f * 0.9f);
            Assert.True(Vector2.Distance(new Vector2(other.X, other.Y), new Vector2(145, 105)) < 1f, $"slot {slot}: {other}"); // an open one as before
        }
        world.Close();
    }

    /// <summary>The share of the ground they cover (4 m squares, past the first 40 m) that four or more of them walked over.</summary>
    private static float SingleFile(List<Vector2>[] trails)
    {
        Dictionary<(int, int), int> walkers = [];
        foreach (List<Vector2> trail in trails)
            foreach ((int, int) cell in trail.Where(p => p.X is > 40 and < 230).Select(p => ((int)(p.X / 4), (int)(p.Y / 4))).Distinct())
                walkers[cell] = walkers.GetValueOrDefault(cell) + 1;
        return walkers.Values.Where(n => n >= 4).Sum() / (float)walkers.Values.Sum();
    }

    [Fact]
    public void Players_sent_to_one_place_do_not_walk_there_in_one_file()
    {
        (World onWorld, List<Vector2>[] on) = Walk(true, 90, false, seed: 21);
        (World offWorld, List<Vector2>[] off) = Walk(false, 90, false, seed: 21);
        Assert.True(onWorld.Stats.OwnWays > 0);
        Assert.Equal(0, offWorld.Stats.OwnWays);
        Assert.Equal(0, onWorld.Stats.Faults + offWorld.Stats.Faults);
        float a = SingleFile(on), b = SingleFile(off);
        Assert.True(a < 0.7f * b, $"{a:0%} in single file with own ways, {b:0%} without");
        // And they still get there, as many as before (not everyone sets out: some roam or prowl).
        int Arrive(List<Vector2>[] trails) => trails.Count(t => t.Any(p => p.X > 255));
        Assert.True(Arrive(on) >= Arrive(off) - 2, $"{Arrive(on)} reached the far end, {Arrive(off)} without own ways");
    }

    [Fact]
    public void Attackers_stop_at_the_line_before_their_objective_until_it_is_down()
    {
        int past = 0, heed = 0;
        (World world, _) = Walk(true, 100, true, each: (w, t, seen) =>
        {
            if (t != 50 * Simulation.TickHz)
                return;
            heed = w.Agents.Count(a => w.Nav.HeedsFirstLine(a));
            past = w.Agents.Count(a => w.Nav.HeedsFirstLine(a) && seen.Entities[a.EntityIndex].X > 215);
            w.SetGoals(new GoalsMessage
            {
                Goals = [new InteractTargetGoal { Id = 0, X = 280, Y = 80, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 }, Bunker(1, 45, 0), Bunker(2, 105, 0)],
            });
        });
        Assert.True(heed >= 8);
        Assert.True(world.Stats.FirstLineStays >= 5, $"{world.Stats.FirstLineStays} stays at the line");
        Assert.True(past <= heed / 3, $"{past} of {heed} had walked past a standing line");
        Assert.DoesNotContain(world.Agents, world.Nav.StaysAtLine);
    }

    /// <summary>
    /// 2026-12-22: a route's corners stood exactly on the walls' edge. From there the next stretch could not be seen, and
    /// a walker went back to the corner and round it in circles. They are taken wide, and each can be walked to from the last.
    /// </summary>
    [Fact]
    public void A_routes_corners_stand_off_the_walls()
    {
        World world = new(1, new Simulation(Field, 1).BuildManifest(), Field, new BrainOptions { Seed = 1 });
        List<Vector3> path = [];
        Vector3 at = new(50, 45, 0);
        Assert.True(world.Nav.MapFindPath(at, new Vector3(260, 105, 0), path, 40000));
        Assert.True(path.Count > 1, "no corner on the way");
        foreach (Vector3 corner in path)
        {
            Assert.True(world.Nav.MapClearPath(at, corner), $"no straight walk from {at} to {corner}");
            at = corner;
        }
        foreach (Vector3 corner in path.SkipLast(1))
            for (int k = 0; k < 8; k++)
                Assert.True(world.Nav.MapOnFloor(corner + new Vector3(MathF.Cos(k * MathF.PI / 4), MathF.Sin(k * MathF.PI / 4), 0) * 0.3f), $"the corner {corner} is against a wall");
    }

    /// <summary>A stick pushed into a wall with nothing gained: along the wall within half a second, not on into it.</summary>
    [Fact]
    public void A_walker_held_by_a_wall_slides_along_it()
    {
        Simulation sim = new(Field, 3);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(59.3f, 45), 0); // a block begins at x 60
        World world = new(1, sim.BuildManifest(), Field, new BrainOptions { ForceFullFidelity = true, Seed = 3 });
        world.AddAgent(sim.BuildSeats().Slots[0].Slot, 0);
        ObserveFrame observe = new();
        ActFrame act = new();
        Agent bot = world.Agents[0];
        Vector2 at = new(59.3f, 45);
        bool slid = false;
        for (int t = 0; t < 15 && !slid; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            if (t > 0) // from then on only the clock: its own skills would press the stick too
                observe.Entities[0].Flags &= ~EntityFlags.Alive;
            world.Tick(observe, act);
            bot.Goal = Goal.Hunt;
            (bot.Intent.Move, bot.Intent.Speed, bot.Intent.Interact) = (Vector2.UnitX, 1f, false);
            world.Nav.FeelTheWall(bot, at, 0);
            slid = bot.Intent.Move.X < 0.9f;
        }
        Assert.True(slid, "it pushed on into the wall");
        Assert.True(world.Nav.MapClearPath(new Vector3(at, 0), new Vector3(at + bot.Intent.Move * 0.6f, 0)), $"it slid into a wall: {bot.Intent.Move}");
    }

    [Fact]
    public void Walkers_on_a_field_of_blocks_hardly_ever_get_stuck()
    {
        (World world, _) = Walk(true, 65, false); // about when the first are there
        Assert.Equal(0, world.Stats.Faults);
        Assert.True(world.Stats.StuckEvents <= 1, $"{world.Stats.StuckEvents} stuck recoveries of 14 walkers in 65 s");
    }

    [Fact]
    public void Taste_in_ground_is_smooth_and_differs_between_players()
    {
        float step = 0, apart = 0;
        for (int i = 0; i < 400; i++)
        {
            Vector2 p = new(i * 3.7f - 500, i * 2.3f - 200);
            float t = NavigationSystem.GroundTaste(1, p, 45f);
            Assert.InRange(t, 0f, 1f);
            step = MathF.Max(step, MathF.Abs(t - NavigationSystem.GroundTaste(1, p + new Vector2(1, 0), 45f)));
            apart += MathF.Abs(t - NavigationSystem.GroundTaste(2, p, 45f)) / 400;
        }
        Assert.True(step < 0.05f, $"{step} in one metre");
        Assert.True(apart > 0.1f, $"{apart} between two players");
    }
}
