using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Feelings, tastes and the walk to work (MindSystem.Feelings.cs).</summary>
public sealed class FeelingsTests
{
    private static World NewWorld(BrainOptions options)
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        Manifest manifest = new()
        {
            Title = "test", Build = "1", TickHz = 30,
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        };
        manifest.SetControl(new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint"], Look = new LookSpec(), Move = new MoveSpec() });
        World world = new(1, manifest, map, options);
        world.AddAgent(0, 0);
        return world;
    }

    private static World NewWorld(ulong seed = 4, bool on = true)
    {
        TuningProfile tuning = new();
        tuning.Individuality.Feelings.Enabled = on;
        return NewWorld(new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
    }

    /// <summary>A world whose one bot has such a persona.</summary>
    private static (World World, Agent Bot) With(Func<Persona, bool> want)
    {
        for (ulong seed = 1; seed < 20000; seed++)
        {
            if (!want(Persona.Generate(seed * 1000003UL + 17)))
                continue;
            World world = NewWorld(seed);
            return (world, world.Agents[0]);
        }
        throw new InvalidOperationException("no such persona");
    }

    [Fact]
    public void The_same_event_leaves_players_feeling_differently()
    {
        var all = Enumerable.Range(1, 2000).Select(s => MindSystem.TemperamentOf(Persona.Generate((ulong)s))).ToList();
        static float Ratio(IEnumerable<float> v)
        {
            float[] s = [.. v.Order()];
            return s[s.Length * 9 / 10] / s[s.Length / 10];
        }
        Assert.True(Ratio(all.Select(t => t.Anger)) > 2.5f, "everyone angers alike");
        Assert.True(Ratio(all.Select(t => t.Fear)) > 2.5f, "everyone scares alike");
        Assert.InRange(all.Average(t => t.Anger), 0.6f, 1.3f);
        Assert.InRange(all.Average(t => t.Fear), 0.6f, 1.3f);
    }

    [Fact]
    public void A_strong_feeling_moves_the_manner_a_step_and_it_wears_off()
    {
        (World world, Agent camper) = With(p => p.Archetype == PlayArchetype.Camper && p.Composure < 0f);
        Assert.Equal(AttackManner.HangBack, world.Mind.MannerNow(camper));
        world.Mind.FeelForTest(camper);
        camper.Felt.Anger = 1f;
        world.Mind.FeelForTest(camper, anger: 0.01f);
        Assert.Equal(AttackManner.Middle, world.Mind.MannerNow(camper)); // it snapped, and comes out

        (world, Agent rusher) = With(p => p.Archetype == PlayArchetype.Rusher);
        world.Mind.FeelForTest(rusher);
        rusher.Felt.Fear = 1f;
        world.Mind.FeelForTest(rusher, fear: 0.01f);
        Assert.Equal(AttackManner.Middle, world.Mind.MannerNow(rusher)); // it has had enough
        rusher.Felt.Fear = 0.01f;
        world.Mind.FeelForTest(rusher);
        Assert.Equal(AttackManner.Rush, world.Mind.MannerNow(rusher));
    }

    [Fact]
    public void Two_players_of_one_archetype_have_their_own_tastes_and_keep_them()
    {
        List<float> hunt = [];
        for (ulong seed = 1; hunt.Count < 60; seed++)
        {
            if (Persona.Generate(seed * 1000003UL + 17).Archetype != PlayArchetype.Duelist)
                continue;
            World world = NewWorld(seed);
            Agent a = world.Agents[0];
            a.Wants.Agenda = MatchAgenda.PlayToWin;
            a.Wants.Collapse = CollapseResponse.None;
            AgentBias one = new() { HuntMult = 1, ChaseMult = 1, CampMult = 1, ObjectiveMult = 1 }, two = one;
            world.Mind.ApplyIndividualityBias(a, ref one);
            world.Mind.ApplyIndividualityBias(a, ref two);
            Assert.Equal(one.HuntMult, two.HuntMult);
            hunt.Add(one.HuntMult);
        }
        hunt.Sort();
        Assert.True(hunt[54] / hunt[6] > 1.5f, $"duelists all like hunting alike ({hunt[6]:F2} to {hunt[54]:F2})");
    }

    [Fact]
    public void Switched_off_nothing_is_felt()
    {
        World world = NewWorld(on: false);
        Agent a = world.Agents[0];
        world.Mind.FeelForTest(a, anger: 1f, fear: 1f, pride: 1f);
        Assert.Equal(0f, a.Felt.Anger + a.Felt.Fear + a.Felt.Pride);
        Assert.Equal(0f, world.Mind.FeltDrive(a));
        Assert.Equal(MindSystem.MannerOf(a.P), world.Mind.MannerNow(a));
        Assert.False(world.Shooter.WalksOwnWay(a, new Vector2(10, 10)));
    }

    [Fact]
    public void Loners_wander_off_and_team_players_do_not()
    {
        (World w1, Agent loner) = With(p => p.Archetype == PlayArchetype.Flanker && p.Obedience < 0.5f && p.Cast == CastKind.Regular);
        loner.Wants.Agenda = MatchAgenda.JustVibing;
        (World w2, Agent medic) = With(p => p.Archetype == PlayArchetype.Medic && p.Obedience > 0.5f);
        medic.Social.LoneWolf = false;
        medic.Wants.Agenda = MatchAgenda.PlayToWin;
        Assert.True(w1.Mind.Independence(loner) > 0.45f, $"the loner stays with the team ({w1.Mind.Independence(loner):F2})");
        Assert.True(w2.Mind.Independence(medic) < 0.1f, $"the medic wanders off ({w2.Mind.Independence(medic):F2})");
    }

    [Fact]
    public void Nobody_goes_their_own_way_while_the_objective_is_short_of_hands()
    {
        Simulation sim = new(MapGenerator.Generate(3, 128, buildings: false), 4);
        for (int i = 0; i < 9; i++)
            sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(20 + 2 * i, 20));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 4 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        GoalsMessage objectives = new();
        objectives.Goals.Add(new InteractTargetGoal { Id = 0, X = 100, Y = 100, Radius = 2.5f, OwnerTeam = 0, Progress = 1, Requires = [] });
        world.SetGoals(objectives);
        ObserveFrame observe = new();
        ActFrame act = new();
        sim.Step();
        sim.FillObserve(observe);
        world.Tick(observe, act);
        foreach (Agent m in world.Agents)
        {
            m.Objectives.Role = Role.Attacker;
            m.Objectives.Site = 0;
            m.Goal = Goal.Objective;
        }
        Agent a = world.Agents[0];
        Assert.True(world.Shooter.CrewHasIt(a), "eight on the way is not enough hands");
        for (int i = 1; i < 6; i++)
            world.Agents[i].Goal = Goal.Hunt; // off hunting, far from it
        Assert.False(world.Shooter.CrewHasIt(a), "three left on it is enough");
    }
}
