using System.Numerics;
using System.Runtime.CompilerServices;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotBrain.Tests;

/// <summary>
/// The brain's kinds of game stand apart (V2-B): a new one needs nothing changed in the brain, two at once hand a player over
/// cleanly, and none of them looks into the mind but through <see cref="MindFrame"/>, <see cref="PlayerHands"/> and
/// <see cref="IPlayerMind"/>.
/// </summary>
public sealed class GenreModuleIsolationTests
{
    // ---- a kind of game the brain has never heard of ----

    /// <summary>
    /// Moths: they hover, on a stick and one button, to the brightest lamp, and flap when they are there. Its way of moving, its goals
    /// and its buttons are not the brain's.
    /// </summary>
    private sealed class ToyModule : IGenreModule
    {
        public const byte HoverMode = 40;
        public const string LampKind = "toy_lamp";
        public const int GoalFly = 7001, GoalFlap = 7002;
        public const uint FlapBit = 1u << 3;
        public static readonly Dictionary<int, Vector2> Lamps = new() { [11] = new(70, 24), [12] = new(12, 60) };

        public sealed class Moth
        {
            public int Lamp, Steps, Proposed;
            public float PatienceSeen = float.NaN, ReactionSeen = float.NaN;
        }

        public List<int> LampIds = [];
        public int Events;

        public string Id => "toy";
        public bool Matches(Manifest manifest) => manifest.Controls.Any(c => c.Locomotion == "hover");
        public object? CreateAgentState(Agent a) => new Moth { Lamp = a.Slot % 2 == 0 ? 11 : 12 };
        public void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals) => LampIds = [.. goals.Where(g => g.WireKind == LampKind).Select(g => g.Id)];
        public bool PlaysGoal(string wireKind) => wireKind == LampKind;
        public void OnEvent(WorldContext ctx, in EventRecord ev) => Events++;
        public bool OwnsControlMode(byte modeId, in ControlContract contract) => modeId == HoverMode;

        public void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates)
        {
            if (a.ModeId != HoverMode)
                return;
            Moth moth = (Moth)ctx.StateOf(a, this)!;
            moth.Proposed++;
            (moth.PatienceSeen, moth.ReactionSeen) = (mind.Patience, hands.ReactionS);
            float far = Vector2.Distance(ctx.PositionOf(a.EntityIndex), Lamps[moth.Lamp]);
            candidates.Add(new Candidate(Id, GoalFly, Math.Clamp(far / 10f, 0f, 1f)));
            candidates.Add(new Candidate(Id, GoalFlap, 0.3f));
        }

        public void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act)
        {
            Moth moth = (Moth)ctx.StateOf(a, this)!;
            moth.Steps++;
            Vector2 to = Lamps[moth.Lamp] - ctx.PositionOf(a.EntityIndex);
            if (winner.GoalId == GoalFly && to.Length() > 0.1f)
            {
                to = Vector2.Normalize(to);
                act.Axis0 = (short)(to.X * 32000);
                act.Axis1 = (short)(to.Y * 32000);
            }
            if (winner.GoalId == GoalFlap)
                act.Held = FlapBit;
        }
    }

    private static ControlContract Hover() => new() { ModeId = ToyModule.HoverMode, Name = "hover", Locomotion = "hover", Aiming = AimingKinds.None, Actions = ["a", "b", "c", "flap"] };

    private static ControlContract Foot() => new()
    {
        ModeId = 7, Name = "foot", Actions = ["fire", "sprint", "reload", "interact"],
        Look = new LookSpec { MaxTurnDegS = 360, MaxPitchDegS = 180 }, Move = new MoveSpec { WalkMS = 4.5f, SprintMS = 6.8f },
    };

    private static Manifest Moths(GridMap map, params byte[] modes) => new()
    {
        Title = "moths", Build = "1", TickHz = 30, LookOutput = "stick",
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        GoalKinds = [ToyModule.LampKind],
        Controls = [.. new[] { Hover(), Foot() }.Where(c => modes.Contains(c.ModeId))],
    };

    /// <summary>A few players on an open field for so many ticks, each in the control mode given, moved by nothing but the axes that come back.</summary>
    private static (World World, ToyModule Toy, List<Vector2[]> Trail, List<ActRecord[]> Sent) Play(int ticks, params byte[] modes)
    {
        GridMap map = MapGenerator.Generate(3, 90);
        Manifest manifest = Moths(map, modes);
        ToyModule? toy = null;
        BrainOptions options = new() { Seed = 5, ForceFullFidelity = true };
        options.Modules.Add(() => toy = new ToyModule());
        World world = new(1, manifest, map, options);
        for (int i = 0; i < modes.Length; i++)
            world.AddAgent(i, i % 2);
        world.SetGoals(new GoalsMessage { Goals = [new UnknownGoal(11, ToyModule.LampKind), new UnknownGoal(12, ToyModule.LampKind)] });
        Vector2[] at = [.. modes.Select((_, i) => new Vector2(40 + 2 * i, 40))];
        List<Vector2[]> trail = [];
        List<ActRecord[]> sent = [];
        ActFrame act = new();
        for (int t = 1; t <= ticks; t++)
        {
            ObserveFrame observe = new() { Tick = (uint)t, TimeMs = (uint)(t * 1000 / 30) };
            for (int i = 0; i < modes.Length; i++)
            {
                observe.Entities[observe.EntityCount++] = new EntityRecord { Id = 100 + (uint)i, Kind = EntityKind.Player, Team = (byte)(i % 2), Flags = EntityFlags.Alive, X = at[i].X, Y = at[i].Y, Health = 254 };
                observe.Agents[observe.AgentCount++] = new AgentRecord { Slot = (ushort)i, Entity = 100 + (uint)i, ControlMode = (ControlMode)modes[i], AmmoInMag = 30, AmmoReserve = 90 };
            }
            if (t == 10)
            {
                EventBatch events = new();
                events.Add(new EventRecord { Kind = EventKind.Score, A = 0, Value = 1 });
                world.OnEvents(events);
            }
            world.Tick(observe, act);
            sent.Add(act.Records[..act.Count]);
            foreach (ActRecord r in sent[^1])
                if (modes[r.Slot] == ToyModule.HoverMode)
                    at[r.Slot] += new Vector2(r.Axis0, r.Axis1) / 32767f * (20f / 30f);
            trail.Add([.. at]);
        }
        return (world, toy!, trail, sent);
    }

    [Fact]
    public void A_kind_of_game_defined_only_here_plays_with_nothing_changed_in_the_brain()
    {
        (World world, ToyModule toy, List<Vector2[]> trail, List<ActRecord[]> sent) = Play(60, 40, 40, 40, 40);
        Assert.Equal(0, world.Stats.Faults);
        Assert.Equal(["toy"], world.Ctx.Modules.Select(m => m.Id)); // no shooting here, and nothing to drive
        Assert.Equal([11, 12], toy.LampIds);
        Assert.Empty(world.SkippedGoals);
        Assert.Equal(1, toy.Events);
        Assert.All(sent, tick => Assert.Equal(4, tick.Length));
        foreach (Agent a in world.Agents)
        {
            ToyModule.Moth moth = Assert.IsType<ToyModule.Moth>(world.Ctx.StateOf(a, toy));
            Assert.Equal(60, moth.Steps);
            Assert.InRange(moth.Proposed, 6, 60);
            Assert.InRange(moth.PatienceSeen, 0f, 1f);
            Assert.InRange(moth.ReactionSeen, 0.05f, 1f);
            Vector2 lamp = ToyModule.Lamps[moth.Lamp];
            float before = Vector2.Distance(new Vector2(40 + 2 * a.Slot, 40), lamp), after = Vector2.Distance(trail[^1][a.Slot], lamp);
            Assert.True(after < before - 25f, $"moth {a.Slot} was {before:F0} m from its lamp and is {after:F0} m");
            Assert.Equal("toy", a.Doing.ModuleId);
        }
        // Each sees to its own: two moths by one lamp went one way, the others another.
        Assert.True(Vector2.Distance(trail[^1][0], trail[^1][1]) > 40);
    }

    [Fact]
    public void Its_own_goals_and_buttons_come_through_once_it_is_there()
    {
        (World world, _, _, List<ActRecord[]> sent) = Play(150, 40, 40);
        Assert.Equal(0, world.Stats.Faults);
        Assert.All(world.Agents, a => Assert.Equal(ToyModule.GoalFlap, a.Doing.GoalId));
        Assert.All(sent[^1], r => Assert.Equal((ToyModule.FlapBit, (short)0, (short)0), (r.Held, r.Axis0, r.Axis1)));
    }

    [Fact]
    public void It_plays_beside_the_brains_own_kinds_each_with_its_own_players()
    {
        (World world, _, List<Vector2[]> trail, _) = Play(60, 40, 7, 40, 7);
        Assert.Equal(0, world.Stats.Faults);
        Assert.Equal(["vehicles", "shooter", "toy"], world.Ctx.Modules.Select(m => m.Id));
        Assert.All(world.Agents, a => Assert.Equal(a.Slot % 2 == 0 ? "toy" : "shooter", a.Doing.ModuleId));
        Assert.True(trail[^1][0].X > 60 && trail[^1][2].X > 60);
    }

    /// <summary>Raider, watchdog and the rest are a shooter's: anywhere else a player has only what it is there for.</summary>
    [Fact]
    public void A_shooters_jobs_are_handed_out_only_where_the_shooter_plays()
    {
        (World toy, _, _, _) = Play(1, [.. Enumerable.Repeat(ToyModule.HoverMode, 48)]);
        Assert.All(toy.Agents, a => Assert.Null(a.Wants.Job));
        Assert.True(toy.Agents.Select(a => a.Wants.Motive).Distinct().Count() >= 5);

        (World beside, _, _, _) = Play(1, [.. Enumerable.Repeat((byte)7, 48)]);
        Assert.Contains("shooter", beside.Ctx.Modules.Select(m => m.Id));
        Assert.InRange(beside.Agents.Count(a => a.Wants.Job is not null), 5, 40);
    }

    /// <summary>The same over a real link, where the server answers HELLO before there is a match: it must ask the modules too.</summary>
    [Fact]
    public void It_plays_over_a_real_link_and_WELCOME_says_so()
    {
        GridMap map = MapGenerator.Generate(3, 90);
        BrainOptions options = new() { Seed = 5, ForceFullFidelity = true };
        ToyModule? toy = null;
        options.Modules.Add(() => toy = new ToyModule());
        using WireLink link = new(map, options);
        Manifest manifest = Moths(map, ToyModule.HoverMode);
        manifest.Controls[0].PerceptionMode = "sonar";
        manifest.GoalKinds.Add("toy_nobodys");
        Welcome welcome = link.Hello(manifest);
        Assert.True(welcome.MapLoaded, string.Join("; ", welcome.Errors ?? []));
        Assert.Contains("control_mode:hover", welcome.Accepted);
        Assert.Contains("goal:" + ToyModule.LampKind, welcome.Accepted);
        Assert.Contains("goal:toy_nobodys", welcome.Rejected);
        Assert.Contains("perception:hover:sonar", welcome.Rejected); // no such way of seeing: as through its own eyes

        link.Frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }, new SeatInfo { Slot = 1, Team = 1 }] });
        link.Frames.WriteJson(MessageType.Objectives, new GoalsMessage { Goals = [new UnknownGoal(11, ToyModule.LampKind), new UnknownGoal(12, ToyModule.LampKind)] });
        Vector2[] at = [new(40, 40), new(42, 40)];
        for (int t = 1; t <= 60; t++)
        {
            ObserveFrame observe = new() { Tick = (uint)t, TimeMs = (uint)(t * 1000 / 30) };
            for (int i = 0; i < 2; i++)
            {
                observe.Entities[observe.EntityCount++] = new EntityRecord { Id = 100 + (uint)i, Kind = EntityKind.Player, Team = (byte)i, Flags = EntityFlags.Alive, X = at[i].X, Y = at[i].Y, Health = 254 };
                observe.Agents[observe.AgentCount++] = new AgentRecord { Slot = (ushort)i, Entity = 100 + (uint)i, ControlMode = (ControlMode)ToyModule.HoverMode };
            }
            ActFrame act = link.Play(observe);
            Assert.Equal(2, act.Count);
            foreach (ActRecord r in act.Records[..act.Count])
                at[r.Slot] += new Vector2(r.Axis0, r.Axis1) / 32767f * (20f / 30f);
        }
        Assert.Equal([11, 12], toy!.LampIds);
        Assert.True(Vector2.Distance(at[0], ToyModule.Lamps[11]) < 10 && Vector2.Distance(at[1], ToyModule.Lamps[12]) < 10, $"the moths are at {at[0]} and {at[1]}");
        lock (link.Log)
            Assert.DoesNotContain(link.Log, line => line.Contains("fault") || line.Contains("left alone"));
    }

    [Fact]
    public void Without_its_module_a_link_is_told_that_nobody_plays_it()
    {
        GridMap map = MapGenerator.Generate(3, 90);
        using WireLink link = new(map);
        Welcome welcome = link.Hello(Moths(map, ToyModule.HoverMode));
        Assert.False(welcome.MapLoaded);
        Assert.Contains("control_mode:hover", welcome.Rejected);
        Assert.Contains("goal:" + ToyModule.LampKind, welcome.Rejected);
        Assert.Contains(welcome.Errors!, e => e.Contains("no control mode"));
    }

    // ---- two kinds at once ----

    /// <summary>
    /// A driver whose car is shot to pieces round it. The vehicle module drives; the shooter's proposal to get out goes before that,
    /// and the pedals are let go. With <see cref="BrainOptions.BailOutUnderFire"/> off, the shooter never asks for it: the driver goes by the vehicle module's own rule.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_driver_hands_over_to_the_shooter_and_gets_out_under_lethal_fire(bool bailsOut)
    {
        GridMap map = VehicleArenas.Town();
        Simulation sim = new(map, 91) { HumansSit = true };
        sim.SetMode(SmallMode.Zone, 200, 60);
        string fleet = Path.GetTempFileName();
        File.WriteAllText(fleet, VehicleArenas.File(VehicleArenas.Rows(1, 1, 60, 640, 350, 14)));
        sim.Vehicles = new SandboxVehicles(fleet, map);
        File.Delete(fleet);
        for (int i = 0; i < 2; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)i);
        World world = new(1, sim.BuildManifest(), map, new BrainOptions { Seed = 1, ForceFullFidelity = true, WaitForDriveRoutes = true, BailOutUnderFire = bailsOut });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        Agent? driver = null;
        int hitFrom = 0, outAt = 0, fought = 0;
        bool asked = false;
        for (int t = 0; t < 30 * 30 && outAt == 0; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            driver ??= world.Agents.FirstOrDefault(a => a.Vehicle.Mode == ControlMode.Drive && MathF.Abs(a.Vehicle.DriveStick.Y) > 0.3f);
            if (driver is not null && hitFrom == 0)
            {
                Assert.Equal("vehicles", driver.Doing.ModuleId);
                hitFrom = t;
            }
            if (driver is { Vehicle.VehicleIndex: >= 0 and var riding } && t < hitFrom + 150)
            {
                // A second and a half to a wreck that still stands: health goes with the blows, as in a game.
                SandboxVehicles.SimVehicle car = sim.Vehicles.All.First(v => v.Id == world.Ctx.VehicleList[riding].Id);
                float blow = car.Spec.Health / 45;
                car.Health = MathF.Max(1, car.Health - blow);
                events.Add(new EventRecord { Kind = EventKind.Damage, A = car.Id, Value = blow });
            }
            world.OnEvents(events);
            world.Tick(observe, act);
            asked |= driver?.Doing.GoalId == ShooterModule.GoalBailOut;
            if (driver is { Vehicle.Mode: ControlMode.Drive } && driver.Doing.GoalId == ShooterModule.GoalBailOut)
            {
                Assert.Equal(("shooter", PriorityTiers.Survival), (driver.Doing.ModuleId, driver.Doing.PriorityTier));
                ActRecord sent = act.Records[..act.Count].Single(r => r.Slot == driver.Slot);
                if (sent.Axis0 != 0 || sent.Axis1 != 0)
                    fought++;
            }
            sim.ApplyAct(act);
            if (driver is not null && driver.Vehicle.Mode == ControlMode.FootShooter)
                outAt = t;
            if (driver is not null && t >= hitFrom + 150)
                break;
        }
        Assert.Equal(0, world.Stats.Faults);
        Assert.True(driver is not null, "nobody drove");
        Assert.Equal(bailsOut, asked);
        if (!bailsOut)
            return;
        Assert.InRange(outAt - hitFrom, 1, 90);
        Assert.Equal(0, fought);
        for (int t = 0; t < 10; t++) // on its feet, the shooter's altogether
        {
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        Assert.Equal("shooter", driver.Doing.ModuleId);
        Assert.NotEqual(ShooterModule.GoalBailOut, driver.Doing.GoalId);
    }

    [Fact]
    public void The_most_pressing_goes_first_then_the_best_and_what_is_under_way_has_a_little_in_hand()
    {
        Candidate drive = new("vehicles", 1, 0.5f), gun = new("vehicles", 2, 0.6f), walk = new("shooter", 3, 1f), jump = new("shooter", 4, 0.1f, PriorityTiers.Survival, OverrideControlMode: true);
        Assert.Equal(gun, Arbiter.Pick([drive, gun, walk], "vehicles", default)); // the shooter does not have the hands, and does not ask for them
        Assert.Equal(drive, Arbiter.Pick([drive, gun], "vehicles", drive)); // 0.5 and 0.12 for being under way
        Candidate better = gun with { Score = 0.63f };
        Assert.Equal(better, Arbiter.Pick([drive, better], "vehicles", drive));
        Assert.Equal(jump, Arbiter.Pick([drive, gun, jump], "vehicles", gun));
        Assert.Null(Arbiter.Pick([walk], "vehicles", default).ModuleId);
    }

    // ---- the wall ----

    private static string Core([CallerFilePath] string path = "") => Path.Combine(Path.GetDirectoryName(path)!, "..", "BotBrain.Core");

    /// <summary>
    /// No type of the mind's own is named in Modules/, and an agent's persona, character and feelings are not read there. What they read is in
    /// Architecture/ (MindFrame, PlayerHands, IPlayerMind).
    /// </summary>
    [Fact]
    public void The_kinds_of_game_name_nothing_of_the_minds_own()
    {
        static IEnumerable<(string File, Microsoft.CodeAnalysis.SyntaxNode Root)> Read(string folder) =>
            Directory.EnumerateFiles(Path.Combine(Core(), folder), "*.cs", SearchOption.AllDirectories).Select(f => (Path.GetFileName(f), CSharpSyntaxTree.ParseText(File.ReadAllText(f)).GetRoot()));
        HashSet<string> minds = [.. Read("Mind").SelectMany(f => f.Root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()).Select(t => t.Identifier.Text)];
        Assert.Superset(new HashSet<string> { "Persona", "RosterStore", "Mood", "MindSystem", "Character" }, minds);
        List<string> named = [], read = [];
        int looked = 0;
        foreach ((string file, Microsoft.CodeAnalysis.SyntaxNode root) in Read("Modules"))
        {
            looked++;
            foreach (SimpleNameSyntax n in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                bool member = n.Parent is MemberAccessExpressionSyntax m && m.Name == n;
                string name = n.Identifier.Text;
                if (!member && minds.Contains(name))
                    named.Add($"{file}: {name}");
                if (n.Parent is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: nameof(GearUse) } })
                    continue; // GearUse.Self, gear for oneself
                // a.P, a.Char, a.Self, and what it feels and wants: a.Mind says
                if (member && (name is "P" or "Char" or "Self" || n.Parent is MemberAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Felt" } } && name is "Anger" or "Fear" or "Pride" or "Shift"
                    || n.Parent is MemberAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Social" } } && name == "Mood"))
                    read.Add($"{file}: {n.Parent}");
            }
        }
        Assert.True(looked > 40, $"only {looked} files");
        Assert.True(named.Count == 0, "types of the mind named in Modules/: " + string.Join("; ", named.Distinct()));
        Assert.True(read.Count == 0, "the mind read past MindFrame in Modules/: " + string.Join("; ", read.Distinct()));
    }
}
