using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Friends keep together on the way and split up at the fight (SocialGroupSystem.cs, ShooterModule.FriendRoles.cs, V2-D).</summary>
public sealed class AsymmetricPartyTests
{
    private static FriendRoles.Fit Fit(int slot, float point, float flanker, float overwatch, float support, bool helps = false, bool round = false, bool back = false) =>
        new(point, flanker, overwatch, support, helps, round, back, slot);

    private static PartyRole[] Parts(int lead, params FriendRoles.Fit[] who)
    {
        PartyRole[] roles = new PartyRole[who.Length];
        FriendRoles.Assign(who, lead, roles);
        return roles;
    }

    [Fact]
    public void Of_two_the_lead_does_what_comes_naturally_and_the_other_what_goes_with_it()
    {
        FriendRoles.Fit goer = Fit(0, 0.9f, 0.4f, 0.2f, 0.3f), watcher = Fit(0, 0.3f, 0.2f, 0.9f, 0.4f, back: true);
        Assert.Equal([PartyRole.Point, PartyRole.Point], Parts(0, goer, Fit(1, 0.8f, 0.4f, 0.2f, 0.3f)));
        Assert.Equal([PartyRole.Point, PartyRole.Support], Parts(0, goer, Fit(1, 0.4f, 0.4f, 0.2f, 0.9f, helps: true)));
        Assert.Equal([PartyRole.Point, PartyRole.Flanker], Parts(0, goer, Fit(1, 0.4f, 0.9f, 0.2f, 0.3f, round: true)));
        Assert.Equal([PartyRole.Point, PartyRole.Overwatch], Parts(0, goer, watcher with { Slot = 1 }));
        // Two who would both cover: the lead does, and somebody has to go in.
        Assert.Equal([PartyRole.Overwatch, PartyRole.Point], Parts(0, watcher, watcher with { Slot = 1 }));
        Assert.Equal([PartyRole.Point, PartyRole.Overwatch], Parts(1, watcher, watcher with { Slot = 1 }));
    }

    [Fact]
    public void Of_more_the_best_fit_goes_first_and_only_one_in_three_covers_or_goes_round()
    {
        FriendRoles.Fit rusher = Fit(0, 1.2f, 0.4f, 0.1f, 0.3f), flanker = Fit(2, 0.5f, 1.1f, 0.3f, 0.3f), camper = Fit(3, 0.2f, 0.3f, 1.2f, 0.4f);
        Assert.Equal([PartyRole.Point, PartyRole.Point, PartyRole.Flanker, PartyRole.Overwatch], Parts(0, rusher, rusher with { Slot = 1 }, flanker, camper));

        // Alike: the lower seat has the part, in whatever order they are asked.
        FriendRoles.Fit c5 = camper with { Slot = 5 };
        Assert.Equal(PartyRole.Overwatch, Parts(0, rusher, camper, c5)[1]);
        Assert.Equal(PartyRole.Overwatch, Parts(0, rusher, c5, camper)[2]);

        Random draw = new(1);
        for (int k = 0; k < 2000; k++)
        {
            int n = 3 + draw.Next(4);
            var who = new FriendRoles.Fit[n];
            for (int i = 0; i < n; i++)
                who[i] = FriendRoles.FitOf(Persona.Generate((ulong)draw.NextInt64()), i);
            PartyRole[] parts = Parts(draw.Next(n), who);
            Assert.Equal(parts, Parts(0, who));
            Assert.DoesNotContain(PartyRole.Member, parts);
            Assert.True(parts.Count(p => p == PartyRole.Overwatch) <= n / 3 && parts.Count(p => p == PartyRole.Flanker) <= n / 3 && parts.Count(p => p == PartyRole.Support) <= n / 3);
            Assert.Contains(PartyRole.Point, parts);
        }
    }

    /// <summary>240 m of open ground with some cover in the way; an objective of the others' near the far end.</summary>
    private static GridMap Field()
    {
        const int size = 240;
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
        for (int k = 0; k < 24; k++) // boxes about, off the middle of the way
        {
            int x = 40 + 37 * k % 170, y = 40 + 53 * k % 160;
            if (Vector2.Distance(new Vector2(x, y), Site) > 12)
                for (int dy = 0; dy < 3; dy++)
                    for (int dx = 0; dx < 3; dx++)
                        blocked[(y + dy) * size + x + dx] = 1;
        }
        List<MapPoint> points = [];
        for (int i = 0; i < 4; i++)
        {
            points.Add(new MapPoint(MapPointKind.Spawn, 0, i, new Vector2(15, 105 + 10 * i), 2));
            points.Add(new MapPoint(MapPointKind.Spawn, 1, 10 + i, new Vector2(228, 20 + 8 * i), 2));
        }
        for (int i = 0; i < 12; i++) // friends catch up by the same ways as anybody goes about
            points.Add(new MapPoint(MapPointKind.Interest, 255, 20 + i, new Vector2(40 + 45 * (i / 3), 60 + 60 * (i % 3)), 3));
        return new GridMap("friends", size, size, 1f, blocked, points);
    }

    private static readonly Vector2 Site = new(190, 120);

    private sealed record Walk(List<float> OnTheWay, Dictionary<int, float> FurthestOut, HashSet<PartyRole> Parts, World World);

    private static Walk Play(ulong seed, int friends, bool roles = true)
    {
        Simulation sim = new(Field(), seed);
        for (int i = 0; i < friends; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(15, 105 + 10 * i));
        TuningProfile tuning = new();
        tuning.Social.AsymmetricRoles = roles;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        foreach (Agent a in world.Agents)
            (a.Social.Party, a.Social.LoneWolf) = (0, false);
        world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = Site.X, Y = Site.Y, Radius = 3f, OwnerTeam = 1, Progress = 1, Requires = [] }] });
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        Walk walk = new([], [], [], world);
        for (int t = 0; t < 90 * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            foreach (Agent a in world.Agents) // all of them there for it
                if (a.Objectives.Role is not Role.Attacker)
                    (a.Objectives.Role, a.Objectives.Site) = (Role.Attacker, 0);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            if (t < 12 * Simulation.TickHz || t % 15 != 0)
                continue;
            float nearest = sim.Players.Min(p => Vector2.Distance(p.Position, Site));
            foreach (Agent a in world.Agents)
            {
                SimPlayer me = sim.Players[a.Slot];
                if (a.Social.PlaysPart != PartyRole.Solo)
                    walk.Parts.Add(a.Social.PlaysPart);
                if (world.Mind.CompanyLead(a) is not { } lead)
                    continue;
                float apart = Vector2.Distance(me.Position, sim.Players[lead.Slot].Position);
                if (nearest > 55)
                    walk.OnTheWay.Add(apart);
                else if (a.Social.PlaysPart is PartyRole.Flanker or PartyRole.Overwatch)
                    walk.FurthestOut[a.Slot] = MathF.Max(walk.FurthestOut.GetValueOrDefault(a.Slot), apart);
            }
        }
        world.Close();
        Assert.Equal(0, world.Stats.Faults);
        return walk;
    }

    private static float At(List<float> all, float share)
    {
        List<float> s = [.. all.Order()];
        return s[(int)(share * (s.Count - 1))];
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Friends_walk_there_together_and_split_up_when_they_get_there(int friends)
    {
        Walk[] all = new Walk[12];
        Parallel.For(0, all.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => all[i] = Play((ulong)i + 1, friends));
        List<float> way = [.. all.SelectMany(w => w.OnTheWay)], there = [.. all.SelectMany(w => w.FurthestOut.Values)];
        Assert.True(way.Count > 100, $"only {way.Count} looks on the way");
        Assert.True(At(way, 0.9f) <= 25f, $"on the way friends are {At(way, 0.5f):F1} m apart, {At(way, 0.9f):F1} m one time in ten");
        Assert.True(there.Count >= (friends == 2 ? 2 : 10), $"only {there.Count} went round or covered for their lead");
        Assert.True(At(there, 0.5f) >= 18f, $"those who go round or cover get {At(there, 0.5f):F1} m from their lead at the most");
        int split = all.Count(w => w.Parts.Count >= 2);
        Assert.True(split >= (friends == 2 ? 6 : 10), $"only {split} of {all.Length} parties had more than one part");
    }

    [Fact]
    public void Switched_off_nobody_has_a_part()
    {
        Walk walk = Play(3, 4, roles: false);
        Assert.Empty(walk.Parts);
        Assert.Equal(0, walk.World.Stats.FriendsGoneOff + walk.World.Stats.FriendWraps);
    }

    /// <summary>Earliest wave, then the best leader, then the lowest seat; and one who has gone off neither leads nor follows until the next life.</summary>
    [Fact]
    public void Who_leads_and_who_goes_off()
    {
        Simulation sim = new(Field(), 5);
        for (int i = 0; i < 3; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(15, 105 + 10 * i));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        foreach (Agent a in world.Agents)
            (a.Social.Party, a.Social.LoneWolf) = (0, false);
        ObserveFrame observe = new();
        sim.Step();
        sim.FillObserve(observe);
        world.Tick(observe, new ActFrame());
        foreach (Agent a in world.Agents)
            a.Social.SpawnedAt = 1;
        world.Mind.RefreshParties();
        Agent best = world.Agents.OrderByDescending(a => a.P.Leadership).ThenBy(a => a.Slot).First();
        Assert.All(world.Agents, a => Assert.Equal(a == best ? null : best, world.Mind.CompanyLead(a)));

        Agent early = world.Agents.First(a => a != best);
        foreach (Agent a in world.Agents)
            a.Social.SpawnedAt = a == early ? 1 : 30;
        world.Mind.RefreshParties();
        Assert.All(world.Agents, a => Assert.Equal(a == early ? null : early, world.Mind.CompanyLead(a)));

        early.Social.GoneOffLife = early.Spawn.Lives;
        Assert.Null(world.Mind.CompanyLead(early));
        Assert.All(world.Agents.Where(a => a != early), a => Assert.NotEqual(early, world.Mind.CompanyLead(a)));
        early.Spawn.Lives++;
        world.Mind.RefreshParties();
        Assert.All(world.Agents.Where(a => a != early), a => Assert.Equal(early, world.Mind.CompanyLead(a)));
        world.Close();
    }
}
