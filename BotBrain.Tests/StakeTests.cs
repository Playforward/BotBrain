using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The owner, 2026-12-21, after the live Unalaska Domination of 2026-12-20
/// (the attacking side kept 43-49% of its objective players as defenders of
/// nothing, a median 151 m from their objective): "if all bunkers are
/// destroyed there is no need to defend the back unless the enemies managed
/// to repair a bunker then that should be taken care of". An attacking side
/// holds defender seats only while it owns an objective it can lose
/// (ShooterModule.Objectives.cs RebalanceStakes).
/// </summary>
public sealed class StakeTests
{
    private static int Count(World world, byte team, Role role) => world.Agents.Count(a => a.Team == team && a.Objectives.Role == role);

    [Fact]
    public void An_attacking_side_keeps_defenders_only_while_it_holds_something_it_can_lose()
    {
        GridMap map = MapGenerator.Generate(14, 160, buildings: false);
        Simulation sim = new(map, 7);
        for (int i = 0; i < 24; i++)
            sim.AddPlayer(PlayerKind.Bot, i < 12 ? (byte)0 : (byte)1, new Vector2(i < 12 ? 20 : 140, 40 + (i % 12) * 6), 0);
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 7, Tuning = Fixtures.WithoutIndividuality() });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        world.SetGoals(new GoalsMessage
        {
            Goals =
            [
                new InteractTargetGoal { Id = 0, X = 80, Y = 45, Z = map.GroundAt(new Vector2(80, 45)), Radius = 4, OwnerTeam = 1, Progress = 1 },
                new InteractTargetGoal { Id = 1, X = 80, Y = 115, Z = map.GroundAt(new Vector2(80, 115)), Radius = 4, OwnerTeam = 1, Progress = 1 },
            ],
        });
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        void Run(int ticks, EventRecord? inject = null)
        {
            for (int t = 0; t < ticks; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                if (t == 0 && inject is { } e)
                {
                    EventBatch one = new();
                    one.Add(e);
                    world.OnEvents(one);
                }
                world.Tick(observe, act);
                sim.ApplyAct(act);
            }
        }

        Run(3 * Simulation.TickHz);
        // Owning nothing: every objective player of team 0 attacks; team 1, owning both, defends with most.
        Assert.Equal(0, Count(world, 0, Role.Defender));
        Assert.True(Count(world, 0, Role.Attacker) >= 9, $"team 0 attackers {Count(world, 0, Role.Attacker)}");
        Assert.True(Count(world, 1, Role.Defender) > Count(world, 1, Role.Attacker), "the side owning everything defends with most");

        // Team 0 takes A, which team 1 can take back: it has something to lose, and seats come back,
        // in proportion: one objective held at risk against one still to take is half the usual defence
        // (about 5 of 12 usually, so 2 or 3).
        Run(Simulation.TickHz, new EventRecord { Kind = EventKind.Objective, A = 0, B = 0, C = 0, Value = 1f });
        int defenders = Count(world, 0, Role.Defender);
        Assert.True(defenders is >= 1 and <= 4, $"team 0 defenders once it holds A: {defenders}");

        // A locks for good: nothing to lose again, and every one of them goes back to attacking.
        Run(Simulation.TickHz, new EventRecord { Kind = EventKind.Objective, A = 0, B = 0, C = (uint)ObjectiveFlags.Locked, Value = 1f });
        Assert.Equal(0, Count(world, 0, Role.Defender));
        world.Close();
    }

    /// <summary>
    /// The owner, 2026-12-21, on structures: "some people will seek out those objectives themselves while
    /// others will join in when tagged". A gate draws a bot that is neither a scout nor tagged only when it
    /// stands between the bot and the objective it plays (ShooterModule.Armour.cs ChargeScore): live, every gate
    /// within 45 m drew bots off the push.
    /// </summary>
    [Fact]
    public void A_gate_counts_as_in_the_way_only_between_the_bot_and_its_objective()
    {
        Vector2 bot = new(0, 0), objective = new(100, 0);
        Assert.True(ShooterModule.OnTheWay(bot, new Vector2(40, 0), objective, 10));      // straight on the route
        Assert.True(ShooterModule.OnTheWay(bot, new Vector2(40, 15), objective, 10));     // a little off it
        Assert.False(ShooterModule.OnTheWay(bot, new Vector2(-30, 0), objective, 10));    // behind the bot
        Assert.False(ShooterModule.OnTheWay(bot, new Vector2(40, 45), objective, 10));    // well off to the side
    }
}
