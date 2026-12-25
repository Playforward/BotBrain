using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;
using Xunit;

namespace BotBrain.Tests;

/// <summary>Friends of one party go about together (ShooterModule.Company.cs).</summary>
public class CompanyTests
{
    /// <summary>Two sides of 16 roaming for two minutes; the distance from each partied bot to the nearest living friend, twice a second,
    /// while neither is in a fight (a fight comes first, and this field is one long fight).</summary>
    private static List<float> FriendDistances(ulong seed, bool company)
    {
        Simulation sim = new(BrainTests.PartiesField(), seed);
        for (int i = 0; i < 32; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        TuningProfile tuning = new();
        tuning.Social.Company.Enabled = company;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        Dictionary<int, int> party = world.Agents.Where(a => a.Social.Party >= 0).ToDictionary(a => a.Slot, a => a.Social.Party);
        List<float> all = [];
        Run(sim, world, 120, t =>
        {
            if (t % 15 != 0)
                return;
            HashSet<int> free = [.. world.Agents.Where(a => a.Goal is not (Goal.Engage or Goal.Cover)).Select(a => a.Slot)];
            foreach (SimPlayer p in sim.Players.Where(p => p.Alive && free.Contains(p.Slot) && party.ContainsKey(p.Slot)))
            {
                List<float> friends = [.. sim.Players.Where(o => o != p && o.Alive && free.Contains(o.Slot) && party.GetValueOrDefault(o.Slot, -1) == party[p.Slot])
                    .Select(o => Vector2.Distance(o.Position, p.Position))];
                if (friends.Count > 0)
                    all.Add(friends.Min());
            }
        });
        Assert.Equal(0, world.Stats.Faults);
        world.Close();
        return all;
    }

    private static void Run(Simulation sim, World world, int seconds, Action<int> each)
    {
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            each(t);
        }
    }

    /// <summary>The friends themselves, not whoever is nearest: a crowded field hides a party that has come apart.</summary>
    [Fact]
    public void Friends_stay_nearer_to_each_other_than_the_loose_leans_kept_them()
    {
        List<float>[] on = new List<float>[12], off = new List<float>[12];
        Parallel.For(0, 12, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            on[i] = FriendDistances((ulong)i + 1, company: true);
            off[i] = FriendDistances((ulong)i + 1, company: false);
        });
        List<float> with = [.. on.SelectMany(x => x)], without = [.. off.SelectMany(x => x)];
        with.Sort();
        without.Sort();
        float near = with[with.Count / 2], loose = without[without.Count / 2];
        // Six sets of twelve seeds gave 0.54 to 0.70 (2026-12-22): well clear of that, so that luck never decides it.
        Assert.True(near <= 0.85f * loose, $"friends are {near:F1} m apart going about together, {loose:F1} m with the leans alone");
    }

    /// <summary>Two friends and an enemy far off that never moves: the one left behind catches up, and only one of them leads.</summary>
    [Fact]
    public void One_of_two_friends_leads_and_the_other_catches_up()
    {
        Simulation sim = new(BrainTests.PartiesField(), 3);
        SimPlayer one = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 40)), two = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 110));
        sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(152, 150));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 3, Tuning = Fixtures.WithoutIndividuality() });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        foreach (Agent a in world.Agents)
            (a.Social.Party, a.Social.LoneWolf) = (a.Slot < 2 ? 0 : -1, false);
        world.SetGoals(sim.BuildObjectives());
        List<float> late = [];
        Run(sim, world, 60, t =>
        {
            if (t < 25 * Simulation.TickHz || !one.Alive || !two.Alive)
                return;
            late.Add(Vector2.Distance(one.Position, two.Position));
            Assert.True(world.Mind.CompanyLead(world.Agents[0]) is null != world.Mind.CompanyLead(world.Agents[1]) is null, "one leads, the other goes with them");
        });
        world.Close();
        late.Sort();
        Assert.True(late.Count > 0, "never both alive");
        Assert.True(late[late.Count / 2] < 22f, $"70 m apart at the start, still {late[late.Count / 2]:F1} m after 25 s");
        Assert.True(world.Stats.Hunts[(int)HuntReason.Company] > 0, "nobody went after a friend");
    }

    /// <summary>The ones who come back join the one who is out there, whoever led before; a loner has no lead.</summary>
    [Fact]
    public void The_friend_who_has_been_out_longest_leads()
    {
        Simulation sim = new(BrainTests.PartiesField(), 5);
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 40 + 10 * i));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5, Tuning = Fixtures.WithoutIndividuality() });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        foreach (Agent a in world.Agents)
            (a.Social.Party, a.Social.LoneWolf) = (0, false);
        world.SetGoals(sim.BuildObjectives());
        Run(sim, world, 2, _ => { });
        for (int lead = 0; lead < 3; lead++)
        {
            foreach (Agent a in world.Agents)
                a.Social.SpawnedAt = a.Slot == lead ? 0 : 100;
            world.Mind.RefreshParties(); // as it does once a second
            foreach (Agent a in world.Agents)
                Assert.Equal(a.Slot == lead ? null : world.Agents[lead], world.Mind.CompanyLead(a));
        }
        world.Agents[2].Social.LoneWolf = true;
        Assert.Null(world.Mind.CompanyLead(world.Agents[2]));
        world.Close();
    }

    /// <summary>Two friends down in one wave, six places to come back in 200 m apart: mostly the second picks the first one's.</summary>
    [Fact]
    public void Friends_who_wait_to_come_back_pick_the_same_spawn()
    {
        int Together(bool friends)
        {
            int same = 0;
            for (ulong seed = 1; seed <= 40; seed++)
            {
                Simulation sim = new(BrainTests.PartiesField(), seed);
                for (int i = 0; i < 2; i++)
                    sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 40 + 10 * i));
                World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = Fixtures.WithoutIndividuality() });
                foreach (SeatInfo seat in sim.BuildSeats().Slots)
                    world.AddAgent(seat.Slot, seat.Team);
                foreach (Agent a in world.Agents)
                    (a.Social.Party, a.Social.LoneWolf) = (friends ? 0 : -1, false);
                int[] picks = [.. Enumerable.Range(0, 2).Select(slot => world.OnChoice(new ChoiceMessage
                {
                    Slot = slot, Kind = "spawn_point", Current = 5 * slot,
                    Options = [.. Enumerable.Range(0, 6).Select(i => new ChoiceOption { X = 200 * i, Y = 0, Z = 0, Kind = "base" })],
                })!.Option)];
                if (picks[0] == picks[1])
                    same++;
                world.Close();
            }
            return same;
        }

        int friends = Together(true), strangers = Together(false);
        Assert.True(friends >= 20 && friends >= 2 * strangers, $"friends came back in together {friends} times of 40, strangers {strangers}");
    }
}
