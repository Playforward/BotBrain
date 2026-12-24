using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Match goals, plans, characters and fighting styles (ShooterModule.Plans.cs, ShooterModule.FightStyles.cs, Character.cs).</summary>
public sealed class PlansTests
{
    private static World NewWorld(ulong seed = 4, bool on = true, int bots = 1)
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        Manifest manifest = new()
        {
            Title = "test", Build = "1", TickHz = 30,
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        };
        manifest.SetControl(new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint"], Look = new LookSpec(), Move = new MoveSpec() });
        TuningProfile tuning = new();
        tuning.Individuality.Plans.Enabled = on;
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        for (int i = 0; i < bots; i++)
            world.AddAgent(i, (byte)(i % 2));
        return world;
    }

    [Fact]
    public void Characters_are_extreme_somewhere_and_always_the_same()
    {
        List<float[]> all = [];
        for (ulong s = 1; s <= 2000; s++)
        {
            Persona p = Persona.Generate(s);
            Character c = Character.Of(p);
            Assert.Equal(c, Character.Of(Persona.Generate(s)));
            all.Add([c.Restless, c.Stubborn, c.Loyal, c.Greedy, c.Spiteful, c.Nosy, c.Dutiful, c.Footwork, c.Closeness, c.Sly]);
        }
        for (int t = 0; t < 10; t++)
        {
            Assert.InRange(all.Average(c => c[t]), 0.4f, 0.6f);
            Assert.True(all.Count(c => c[t] is < 0.2f or > 0.8f) > all.Count(c => c[t] is > 0.35f and < 0.65f), $"trait {t} is mostly average");
        }
        Assert.True(all.Count(c => c.Count(v => v is < 0.2f or > 0.8f) >= 2) > 1800, "too many players are average at everything");
    }

    [Fact]
    public void What_a_player_wants_from_the_match_decides_what_it_sets_out_to_do()
    {
        World world = NewWorld();
        Agent a = world.Agents[0];
        PlanKind Top(MatchAgenda agenda)
        {
            a.Wants.Agenda = agenda;
            a.Char = new Character(.5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f);
            float[] w = new float[WorldContext.PlanKinds];
            world.Mind.PlanWants(a, w);
            return (PlanKind)Array.IndexOf(w, w.Max());
        }
        Assert.Equal(PlanKind.Take, Top(MatchAgenda.Strategist));
        Assert.Equal(PlanKind.Prowl, Top(MatchAgenda.TopScorer));
        Assert.Equal(PlanKind.Raid, Top(MatchAgenda.Raider));
        Assert.Equal(PlanKind.Patrol, Top(MatchAgenda.Watchdog));
        Assert.Equal(PlanKind.Fix, Top(MatchAgenda.Fixer));
        Assert.Equal(PlanKind.StickWith, Top(MatchAgenda.Sidekick));
        Assert.Equal(PlanKind.HuntPlayer, Top(MatchAgenda.GrudgeHunter));
    }

    [Fact]
    public void What_a_player_wants_shapes_how_it_attacks_and_where_it_defends()
    {
        World on = NewWorld(), off = NewWorld(on: false);
        (AttackManner, PostBand) As(World w, MatchAgenda agenda)
        {
            w.Agents[0].Wants.Agenda = agenda;
            return (w.Mind.MannerNow(w.Agents[0]), w.Shooter.BandNow(w.Agents[0]));
        }
        Assert.Equal((AttackManner.Rush, PostBand.Forward), As(on, MatchAgenda.Raider));
        Assert.Equal((AttackManner.HangBack, PostBand.Off), As(on, MatchAgenda.BacklineDuelist));
        Assert.Equal(PostBand.On, As(on, MatchAgenda.Strategist).Item2);
        Assert.Equal(As(off, MatchAgenda.PlayToWin), As(off, MatchAgenda.Raider));
    }

    [Fact]
    public void A_lobby_holds_many_match_goals_and_off_only_the_older_ones()
    {
        World on = NewWorld(3, bots: 64), off = NewWorld(3, on: false, bots: 64);
        Assert.True(on.Agents.Select(a => a.Wants.Agenda).Distinct().Count() >= 10);
        Assert.All(off.Agents, a => Assert.True(a.Wants.Agenda <= MatchAgenda.JustVibing, $"{a.Wants.Agenda} with plans off"));
        Assert.True(on.Agents.GroupBy(a => a.Wants.Agenda).Max(g => g.Count()) < 20, "one goal swamps the lobby");
    }

    [Fact]
    public void Players_have_their_own_ways_of_fighting()
    {
        World world = NewWorld(5, bots: 64);
        Dictionary<FightStyle, int> favourite = [];
        foreach (Agent a in world.Agents)
        {
            float[] w = new float[ShooterModule.FightStyles];
            world.Shooter.FightWants(a, 20f, false, false, w);
            FightStyle f = (FightStyle)Array.IndexOf(w, w.Max());
            favourite[f] = favourite.GetValueOrDefault(f) + 1;
        }
        Assert.True(favourite.Count >= 5, string.Join(", ", favourite));
        Assert.True(favourite.Values.Max() < 32, "half the lobby fights one way: " + string.Join(", ", favourite));
    }

    /// <summary>Ten of one side with an objective of their own and nobody about.</summary>
    private static World Quiet(bool on)
    {
        Simulation sim = new(MapGenerator.Generate(3, 128, buildings: false), 4);
        for (int i = 0; i < 10; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(56 + 2 * i, 60));
        TuningProfile tuning = new();
        tuning.Individuality.Plans.Enabled = on;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 4, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        GoalsMessage objectives = new();
        objectives.Goals.Add(new InteractTargetGoal { Id = 0, X = 64, Y = 64, Radius = 2.5f, OwnerTeam = 0, Progress = 1, Requires = [] });
        world.SetGoals(objectives);
        ObserveFrame observe = new();
        ActFrame act = new();
        for (int t = 0; t < 30 * 90; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        return world;
    }

    [Fact]
    public void Defenders_with_nothing_to_shoot_at_walk_round_their_objective()
    {
        Assert.True(Quiet(true).Stats.PatrolLegs >= 5);
        Assert.Equal(0, Quiet(false).Stats.PatrolLegs);
    }

    [Fact]
    public void A_death_too_many_ends_a_plan_and_the_stubborn_take_more()
    {
        World world = NewWorld();
        Agent a = world.Agents[0];
        int Deaths(float stubborn)
        {
            a.Char = a.Char with { Stubborn = stubborn };
            a.Plan.Kind = PlanKind.Raid;
            a.Plan.Deaths = 0;
            int n = 0;
            while (a.Plan.Kind != PlanKind.None && n < 20)
            {
                world.Mind.PlanDeathForTest(a);
                n++;
            }
            return n;
        }
        Assert.Equal(2, Deaths(0f));
        Assert.Equal(5, Deaths(1f));
    }
}
