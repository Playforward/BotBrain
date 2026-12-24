using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The game's special moves: the map tool finds where they lead, the brain uses the ones it carries, and a body that
/// flies them for real gets there (NavigationSystem.Moves.cs, MoveLinkBuild.cs, SimMoves.cs).
/// </summary>
public sealed class MovesTests
{
    private static readonly MoveVerb[] Listed =
    [
        new() { Id = "high_jump", Kind = MoveKinds.Leap, Action = "jump", UpMS = 13.5f, RunMS = 5f, AirAccelMS2 = 4.5f, AirMaxMS = 9, GravityMS2 = 18 },
        new() { Id = "two_jumps", Kind = MoveKinds.Leap, Action = "jump", UpMS = 9f, SecondUpMS = 9f, RunMS = 5f, AirAccelMS2 = 4.5f, AirMaxMS = 9, GravityMS2 = 18 },
        new() { Id = "hook", Kind = MoveKinds.Pull, ReachM = 25, RiseM = 12, SpeedMS = 18, CooldownS = 3 },
        new() { Id = "wing", Kind = MoveKinds.Glide, ReachM = 60, SpeedMS = 11, SinkMS = 3, GravityMS2 = 18 },
    ];

    /// <summary>
    /// A yard 120 m across with a wall-sided block in its middle, <paramref name="high"/> m up, whose one way up is a
    /// long ramp on its far side: from the near side it is a walk of 100 m or so, or one good jump.
    /// </summary>
    private static (TriangleMesh Mesh, GridMap Map) Yard(float high, params MoveVerb[] moves)
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        Quad(new(0, 0, 0), new(120, 0, 0), new(120, 60, 0), new(0, 60, 0));
        Quad(new(40, 10, high), new(70, 10, high), new(70, 50, high), new(40, 50, high)); // the block's top
        foreach ((Vector2 a, Vector2 b) in new (Vector2, Vector2)[] { (new(40, 10), new(70, 10)), (new(70, 10), new(70, 20)), (new(70, 26), new(70, 50)), (new(70, 50), new(40, 50)), (new(40, 50), new(40, 10)) })
            Quad(new(a, 0), new(b, 0), new(b, high), new(a, high));
        Quad(new(70, 20, high), new(70 + 5 * high, 20, 0), new(70 + 5 * high, 26, 0), new(70, 26, high)); // the ramp
        TriangleMesh mesh = new([.. v], [.. t]);
        List<MapSeed> seeds = [new(new Vector3(10, 30, 0), 0, 1), new(new Vector3(112, 50, 0), 1, 2)];
        GridMap map = MeshMapBuilder.Build("moves-yard", mesh, seeds, new MeshMapOptions(), out _);
        // Drops all the way down, so that whoever is up can always walk away.
        NavMap.Body body = NavMeshBuild.Default with { MaxDrop = 12 };
        NavMap nav = NavMeshBuild.Build(mesh, body, [], traversal: null, out _);
        nav.KeepReachable([.. seeds.Select(s => s.Position)]);
        map = map.WithNav(nav, [new(MapPointKind.Spawn, 0, 1, new(10, 30), 1, 0), new(MapPointKind.Spawn, 1, 2, new(112, 50), 1, 0), new(MapPointKind.Interest, 255, 3, new(50, 30), 4, high), new(MapPointKind.Interest, 255, 4, new(20, 50), 4, 0)]);
        return (mesh, moves.Length == 0 ? map : map.WithMoves(new MoveLinkBuild(mesh, nav, body).Build([.. moves.Select(Shape)], [.. seeds.Select(s => s.Position)])));
    }

    private static MoveShape Shape(MoveVerb m) => MovesFile.Read(System.Text.Json.JsonSerializer.Serialize(new[] { m }, Json.Options), 9.81f)[0];

    [Fact]
    public void A_leap_with_a_second_press_goes_higher_and_the_arc_ends_where_it_says()
    {
        MoveShape one = Shape(Listed[0]), two = Shape(Listed[1]);
        Assert.Equal(13.5f * 13.5f / 36f, one.Top, 3);
        Assert.Equal(4.5f, two.Top, 3); // two of 2.25 m on top of each other
        foreach (MoveShape m in new[] { one, two })
            for (float rise = -6; rise < m.Top; rise += 1)
                Assert.Equal(rise, m.HeightAt(m.DownAt(rise)), 2);
        Assert.True(float.IsNaN(two.DownAt(5)));
    }

    [Fact]
    public void The_map_tool_finds_where_each_move_leads_and_the_package_keeps_it()
    {
        (_, GridMap map) = Yard(4, Listed);
        MoveLinkMap links = map.Moves!;
        Assert.Equal(Listed.Select(m => m.Id), links.Moves);
        foreach (string up in new[] { "high_jump", "two_jumps", "hook" })
            Assert.Contains(links.Links, l => links.Moves[l.Move] == up && l.From.Z < 0.5f && l.To.Z > 3.5f);
        GridMap back = GridMap.Deserialize(map.Serialize());
        Assert.Equal(links.Links, back.Moves!.Links);
        Assert.Equal(map.Hash(), back.Hash());
        // Too high for a jump, not for a hook.
        MoveLinkMap higher = Yard(8, Listed).Map.Moves!;
        Assert.DoesNotContain(higher.Links, l => l.Move < 2 && l.From.Z < 0.5f && l.To.Z > 7);
        Assert.Contains(higher.Links, l => higher.Moves[l.Move] == "hook" && l.To.Z > 7);
    }

    [Fact]
    public void A_map_without_special_moves_is_the_package_it_always_was() => Assert.Null(GridMap.Deserialize(Yard(4).Map.Serialize()).Moves);

    /// <summary>Bots of one side sent to a zone on the block for a while: the share of that time one of them stood up there, and what the brain counted.</summary>
    private static (float Up, float First, BrainStats Stats, Simulation Sim) Climb(MoveVerb move, bool on = true, int? item = null, bool told = true, float high = 4, float seconds = 45)
    {
        move = System.Text.Json.JsonSerializer.Deserialize<MoveVerb>(System.Text.Json.JsonSerializer.Serialize(move))!;
        move.Item = item;
        (_, GridMap map) = Yard(high, move);
        Simulation sim = new(map, 3) { ExtendedVerbs = true, Moves = [move] };
        sim.Zones.Add(new ZoneState { Id = 1, Position = new Vector2(48, 30), Height = high, Radius = 5 });
        for (int i = 0; i < 5; i++)
            sim.AddPlayer(PlayerKind.Bot, 0);
        World world = new(3, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true, Seed = 3, Tuning = new TuningProfile { Moves = new MovesTuning { Enabled = on } } });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        int up = 0;
        float first = float.PositiveInfinity;
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            if (told)
                world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            if (!sim.Players.Any(p => p.Alive && p.Flight is null && p.Z > high - 0.5f))
                continue;
            up++;
            first = MathF.Min(first, t / (float)Simulation.TickHz);
        }
        return (up / (seconds * Simulation.TickHz), first, world.Stats, sim);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Bots_take_the_short_way_up_and_land_where_it_leads(int which)
    {
        float high = which == 2 ? 8 : 4;
        (_, float walked, BrainStats plain, _) = Climb(Listed[which], on: false, high: high);
        (_, float first, BrainStats stats, Simulation sim) = Climb(Listed[which], high: high);
        Assert.Equal(0, plain.MovesTried);
        Assert.True(stats.MovesLanded > 0 && stats.MovesLanded > 3 * stats.MovesMissed, $"{stats.MovesTried} tried, {stats.MovesLanded} landed, {stats.MovesMissed} missed; {sim.Flights} flights");
        Assert.True(first < walked - 1.5f, $"up after {first:F1} s, {walked:F1} s by the ramp");
    }

    [Fact]
    public void Only_those_who_carry_it_use_it()
    {
        Assert.True(Climb(Listed[0], item: 77).Stats.MovesLanded > 0);
        Assert.Equal(0, Climb(Listed[0], item: 77, told: false).Stats.MovesTried); // nobody told the brain they have it
    }

    [Fact]
    public void A_move_the_body_has_no_button_for_or_the_brain_no_word_for_is_left_out()
    {
        GridMap map = Yard(4).Map;
        Manifest With(string action, string kind) => new()
        {
            Title = "t", Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "jump"],
                Moves = [new MoveVerb { Id = "x", Action = action, Kind = kind, UpMS = 9 }] }],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] }, Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
        };
        Assert.Equal(1, new World(1, With("jump", "leap"), map, new BrainOptions()).Nav.MoveCount);
        Assert.Equal(0, new World(1, With("warp", "leap"), map, new BrainOptions()).Nav.MoveCount);
        Assert.Equal(0, new World(1, With("jump", "teleport"), map, new BrainOptions()).Nav.MoveCount);
    }

    [Fact]
    public void A_dash_is_for_open_ground()
    {
        MoveVerb dash = new() { Id = "dash", Kind = MoveKinds.Burst, SpeedMult = 1.8f, DurationS = 1f, CooldownS = 3 };
        (_, _, BrainStats stats, _) = Climb(dash);
        Assert.True(stats.MoveBursts > 3, $"{stats.MoveBursts} dashes");
    }
}
