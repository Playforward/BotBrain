using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>A quiet objective lends spare defenders to one that is short of them (2026-12-28, ShooterModule.Lending.cs).</summary>
public sealed class LendingTests
{
    private static readonly Vector2 Quiet = new(140, 65), Hot = new(140, 155);

    /// <summary>
    /// Two objectives of one side, a squad's area each, a wall between them. Ten stand at the first with nobody about, two at
    /// the second with six enemies. How many are at each after so long.
    /// </summary>
    private static (int Quiet, int Hot, int LeastQuiet, long Lent) Play(ulong seed, bool lend, bool ordered = false, int seconds = 30, int atQuiet = 10, int enemies = 6)
    {
        const int size = 220;
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
        for (int x = 60; x < 160; x++) // the way round is at the east end
            blocked[110 * size + x] = 1;
        GridMap map = new("lending", size, size, 1f, blocked,
        [
            new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(20, 110), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(200, 110), 3f, MathF.PI),
        ]);
        Simulation sim = new(map, seed) { HumansSit = true };
        List<SimPlayer> first = [.. Enumerable.Range(0, atQuiet).Select(i => sim.AddPlayer(PlayerKind.Bot, 1, Quiet + new Vector2(4 + 3 * (i % 5), 5 * (i / 5) - 3)))];
        List<SimPlayer> second = [.. Enumerable.Range(0, 2).Select(i => sim.AddPlayer(PlayerKind.Bot, 1, Hot + new Vector2(6, 6 * i - 3)))];
        List<SimPlayer> others = [.. Enumerable.Range(0, enemies).Select(i => sim.AddPlayer(PlayerKind.Dummy, 0, Hot + new Vector2(-14 - 3 * (i % 3), 5 * (i / 3) - 3)))];
        SimPlayer person = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(200, 20));
        GoalsMessage goals = new()
        {
            Goals =
            [
                new InteractTargetGoal { Id = 10, X = Quiet.X, Y = Quiet.Y, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [], Squads = [3] },
                new InteractTargetGoal { Id = 11, X = Hot.X, Y = Hot.Y, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [], Squads = [4] },
            ],
        };
        TuningProfile tuning = new();
        tuning.Objectives.LendDefenders = lend;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(goals);
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        int At(Vector2 site) => first.Concat(second).Count(p => p.Alive && Vector2.Distance(p.Position, site) < 45);
        int least = int.MaxValue;
        for (int t = 0; t < 30 * seconds; t++)
        {
            if (t == 1)
            {
                foreach (SimPlayer p in first)
                    sim.Queue(new() { Kind = EventKind.Unit, A = p.Id, B = 3, C = (uint)Ranks.Member, Value = 0 });
                foreach (SimPlayer p in second)
                    sim.Queue(new() { Kind = EventKind.Unit, A = p.Id, B = 4, C = (uint)Ranks.Member, Value = 0 });
                sim.Queue(new() { Kind = EventKind.Unit, A = person.Id, B = 3, C = (uint)Ranks.SquadLeader, Value = 0 });
            }
            if (t == 5)
                foreach (Agent a in world.Agents) // all here to defend, each at its own
                    (a.Objectives.Role, a.Objectives.Site, a.Objectives.SiteRecheckAt) = (Role.Defender, a.Slot < atQuiet ? 0 : 1, 1000);
            if (t == 6 && ordered)
                sim.Queue(new() { Kind = EventKind.Order, A = person.Id, B = 3, C = OrderKinds.ObjectiveFlag | 10, X = float.NaN, Y = float.NaN, Z = float.NaN, Value = OrderKinds.Objective });
            sim.Step();
            foreach (SimPlayer p in first.Concat(second).Concat(others))
                p.Health = 1000; // who is where is what is asked, not who wins
            foreach (SimPlayer p in others)
                p.FiredThisTick = true;
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            if (t > 60)
                least = Math.Min(least, At(Quiet));
        }
        Assert.True(world.Stats.Faults == 0, world.LastFault);
        long lent = world.Stats.Lent;
        world.Close();
        return (At(Quiet), At(Hot), least, lent);
    }

    [Fact]
    public void Spare_defenders_go_where_they_are_short_and_a_garrison_stays()
    {
        int quietOff = 0, hotOff = 0, quietOn = 0, hotOn = 0, least = 99;
        for (ulong seed = 1; seed <= 8; seed++)
        {
            var off = Play(seed, lend: false);
            var on = Play(seed, lend: true);
            (quietOff, hotOff, quietOn, hotOn, least) = (quietOff + off.Quiet, hotOff + off.Hot, quietOn + on.Quiet, hotOn + on.Hot, Math.Min(least, on.LeastQuiet));
            TestContext.Current.SendDiagnosticMessage($"seed {seed}: without {off}, with {on}");
        }
        Assert.True(hotOn >= 8 * 4.5f && hotOn > hotOff + 8, $"at the one attacked by six: {hotOff / 8f} without, {hotOn / 8f} with");
        Assert.True(least >= 2, $"{least} left at the quiet one");
    }

    [Fact]
    public void Nobody_is_lent_against_a_persons_order_or_out_of_a_garrison_or_to_nothing()
    {
        for (ulong seed = 1; seed <= 4; seed++)
        {
            Assert.Equal(0, Play(seed, lend: true, ordered: true).Lent);
            Assert.Equal(0, Play(seed, lend: true, atQuiet: 3).Lent);
            Assert.Equal(0, Play(seed, lend: true, enemies: 0).Lent);
        }
    }
}
