using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Friendly fire (2026-12-15): only where the game says teammates can be hurt.</summary>
public sealed class FriendlyFireTests
{
    private static string _last = "";
    private static World Run(Simulation sim, int ticks, float? friendlyFire, ulong seed)
    {
        Manifest manifest = sim.BuildManifest();
        manifest.Teams.FriendlyFireShare = friendlyFire;
        World world = new(1, manifest, sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(new GoalsMessage());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        return world;
    }

    /// <summary>
    /// Friends standing in a row between a bot and the enemy it fights: where friends
    /// can be hurt the bot mostly holds the trigger for them (a few fire
    /// through); where they cannot, it never waits for them.
    /// </summary>
    [Fact]
    public void A_teammate_in_the_line_of_fire_holds_the_trigger_only_where_friends_can_be_hurt()
    {
        long holds = 0, seen = 0, through = 0, holdsOff = 0, seenOff = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            foreach (float? ff in new float?[] { 0.5f, null })
            {
                Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), seed);
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 30), yaw: 0);
                for (int y = 18; y <= 42; y++)
                    sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(20, y)); // a row of friends across the line of fire
                SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(30, 30));
                World world = Run(sim, 8 * Simulation.TickHz, ff, seed);
                _last = $"noticed {world.Stats.Noticed}, goal ticks engage {world.Stats.GoalTicks[(int)Goal.Engage]}, enemy hp {enemy.Health}";
                Assert.Equal(ff is > 0, world.FriendlyFireOn);
                Assert.Equal(0, world.Stats.Faults);
                if (ff is > 0)
                {
                    holds += world.Stats.MateHoldTicks;
                    seen += world.Stats.MateInLine;
                    through += world.Stats.FiredThrough;
                }
                else
                {
                    holdsOff += world.Stats.MateHoldTicks;
                    seenOff += world.Stats.MateInLine;
                }
            }
        }
        Assert.True(seen >= 1 && holds + through > 0, $"a friend in the line was noticed {seen} times over 6 matches, held {holds} ticks; last: {_last}");
        Assert.Equal(0, holdsOff);
        Assert.Equal(0, seenOff);
    }

    /// <summary>The line of fire: a friend on it counts, one beside it, beyond the target or under it (prone) does not.</summary>
    [Fact]
    public void The_line_of_fire_is_blocked_only_by_a_friend_standing_on_it()
    {
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 1);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 30), yaw: 0);
        SimPlayer friend = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(18, 30.2f));
        sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(30, 30));
        World world = Run(sim, 2, 0.5f, 1);
        Agent a = world.Agents[0];
        Vector2 me = new(10, 30), enemy = new(30, 30);
        float eye = 1.6f, chest = 1.3f;
        Assert.True(world.Shooter.MateInLine(a, me, eye, enemy, chest, 20f), "a friend on the line");
        Assert.False(world.Shooter.MateInLine(a, me, eye, new Vector2(30, 40), chest, 22f), "aiming well to the side of the friend");
        Assert.False(world.Shooter.MateInLine(a, me, eye, new Vector2(15, 30), chest, 5f), "the friend is beyond the target");
        Assert.False(world.Shooter.MateInLine(a, me, eye, enemy, 30f, 20f), "aiming high over the friend");
    }
}
