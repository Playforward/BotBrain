using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Leadership (ShooterModule.Leaders.cs, SandboxLeaders.cs): the trait, the chain of command, orders, followers, tags and strikes.</summary>
public sealed class LeaderTests
{
    private const uint AllSquads = 0xFFFFFFFF;

    /// <summary>
    /// The trait: spread over the whole range, tied only loosely to Savvy (not
    /// every veteran leads well), and a good share of players who would never
    /// set an order. Drawn on its own stream, so a persona's older traits are
    /// what they were.
    /// </summary>
    [Fact]
    public void Leadership_is_its_own_trait_loosely_tied_to_savvy()
    {
        List<Persona> people = [.. Enumerable.Range(1, 5000).Select(i => Persona.Generate((ulong)i * 7919UL + 3))];
        double Corr(Func<Persona, float> x, Func<Persona, float> y)
        {
            double mx = people.Average(p => x(p)), my = people.Average(p => y(p));
            double sxy = people.Sum(p => (x(p) - mx) * (y(p) - my));
            double sx = Math.Sqrt(people.Sum(p => (x(p) - mx) * (x(p) - mx))), sy = Math.Sqrt(people.Sum(p => (y(p) - my) * (y(p) - my)));
            return sxy / (sx * sy);
        }
        double withSavvy = Corr(p => p.Leadership, p => p.Savvy);
        Assert.InRange(withSavvy, 0.1, 0.5);
        Assert.InRange(people.Count(p => p.Leadership > 0.7f) / 5000.0, 0.04, 0.3);
        Assert.InRange(people.Count(p => p.Leadership < 0.25f) / 5000.0, 0.04, 0.35);
        // Veterans who lead badly exist, and so do middling players who lead well.
        Assert.Contains(people, p => p.Savvy > 0.7f && p.Leadership < 0.35f);
        Assert.Contains(people, p => p.Savvy < 0.3f && p.Leadership > 0.7f);
        // Many never set an order.
        double never = people.Count(p => p.Initiative < 0.1f) / 5000.0;
        Assert.InRange(never, 0.2, 0.5);
        // Reading the fight is mostly Savvy, plus Leadership.
        Assert.True(Corr(p => p.ReadsFight, p => p.Savvy) > Corr(p => p.ReadsFight, p => p.Leadership));
        Assert.True(Corr(p => p.ReadsFight, p => p.Leadership) > 0.2);
    }

    private static Simulation Field(int size = 160) => new(MapGenerator.Generate(7, size, buildings: false), 3);

    /// <summary>Two objectives the enemy holds, far apart on an open field: A west of the middle, B east.</summary>
    private static GoalsMessage TwoHeld(float ax, float bx, float y) => new()
    {
        Goals =
        [
            new InteractTargetGoal { Id = 10, X = ax, Y = y, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] },
            new InteractTargetGoal { Id = 11, X = bx, Y = y, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] },
        ],
    };

    /// <summary>Two command-post posts the enemy holds, worked by hand in the sandbox (InteractObjectives).</summary>
    private static InteractObjectives Posts(float ax, float bx, float y, int owner = 1)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-lead-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, $$"""
            { "objectives": [
              { "id": 10, "name": "A", "x": {{ax}}, "y": {{y}}, "z": 0, "owner": {{owner}}, "work": 3, "hold": 20, "undo": 3 },
              { "id": 11, "name": "B", "x": {{bx}}, "y": {{y}}, "z": 0, "owner": {{owner}}, "work": 3, "hold": 20, "undo": 3 } ] }
            """);
        InteractObjectives objectives = new(file);
        File.Delete(file);
        return objectives;
    }

    private static World Run(Simulation sim, int ticks, GoalsMessage objectives, Action<int, Simulation, World>? eachTick = null, ulong seed = 1,
        Action<World>? seated = null, Action<Simulation>? afterStep = null, string? recordTo = null)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = Fixtures.WithoutIndividuality(), RecordDirectory = recordTo });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
        {
            Persona persona = world.AddAgent(seat.Slot, seat.Team);
            sim.SetLeadership(seat.Slot, persona.Leadership);
        }
        seated?.Invoke(world);
        world.SetGoals(objectives);
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
        {
            eachTick?.Invoke(t, sim, world);
            sim.Step();
            afterStep?.Invoke(sim);
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        return world;
    }

    private static EventRecord Unit(SimPlayer p, int squad, int rank, int platoon = 0) =>
        new() { Kind = EventKind.Unit, A = p.Id, B = (uint)squad, C = (uint)rank, Value = platoon };

    private static EventRecord OrderTo(SimPlayer issuer, uint squad, int objective) =>
        new() { Kind = EventKind.Order, A = issuer.Id, B = squad, C = OrderKinds.ObjectiveFlag | (uint)objective, X = float.NaN, Y = float.NaN, Z = float.NaN, Value = OrderKinds.Objective };

    /// <summary>
    /// A person leads (people can lead): their order is an
    /// order like a bot's. One squad of eight bots under a stand-in person
    /// told to take B; most of the bots go and play B, the ones who do not
    /// heed it are the disobedient and the lone wolves, and none of the
    /// heeders plays A.
    /// </summary>
    [Fact]
    public void A_persons_order_sends_most_of_the_squad_and_the_disobedient_drift_off()
    {
        Simulation sim = Field();
        SimPlayer person = sim.AddPlayer(PlayerKind.Human, 0, new Vector2(20, 80));
        List<SimPlayer> bots = [.. Enumerable.Range(0, 15).Select(_ => sim.AddPlayer(PlayerKind.Bot, 0))];
        sim.HumansSit = true;
        sim.Interacts = Posts(55, 125, 80);
        GoalsMessage objectives = sim.BuildObjectives();
        int ordered = -1;
        World world = Run(sim, 30 * 60, objectives, (t, s, w) =>
        {
            if (t == 0)
            {
                s.Queue(Unit(person, 3, Ranks.SquadLeader));
                foreach (SimPlayer b in bots)
                    s.Queue(Unit(b, 3, Ranks.Member));
            }
            if (t == 30 * 8)
            {
                s.Queue(OrderTo(person, 3, 11));
                ordered = t;
            }
        });
        Assert.True(ordered > 0);
        int b = -1;
        for (int i = 0; i < world.Shooter.SiteCount; i++)
            if (world.Shooter.SiteIdOf(i) == 11)
                b = i;
        List<Agent> agents = [.. world.Agents];
        Assert.All(agents, a => Assert.Equal(person.Id, world.Shooter.SquadLeaderOf(a)));
        Assert.All(agents, a => Assert.Equal(b, world.Shooter.SquadOrderSiteOf(a)));
        List<Agent> heeders = [.. agents.Where(a => a.Social.HeedsOrder)];
        List<Agent> others = [.. agents.Where(a => !a.Social.HeedsOrder)];
        Assert.InRange(heeders.Count, 7, 15);
        Assert.NotEmpty(others);
        Assert.All(heeders, a => Assert.True(ShooterModule.SiteOf(a) == b || a.Objectives.Role == Role.Seeker,
            $"slot {a.Slot} heeds but plays {ShooterModule.SiteOf(a)}; b {b}; role {a.Objectives.Role} goal {a.Goal} review {a.Objectives.SiteReviewAt:F1} recheck {a.Objectives.SiteRecheckAt:F1} weighed {a.Social.OrderWeighedAt:F1}"));
        Assert.All(agents.Where(a => a.Social.LoneWolf || a.Objectives.Role == Role.Seeker), a => Assert.False(a.Social.HeedsOrder));
        // Most heeders are actually at B by now, not just meaning to be.
        Vector2 stand = world.Shooter.SiteStandOf(b);
        int there = heeders.Count(a => Vector2.Distance(new Vector2(sim.Players[a.Slot + 1].Position.X, sim.Players[a.Slot + 1].Position.Y), stand) < 30f);
        Assert.True(there >= heeders.Count / 2, $"{there} of {heeders.Count} heeders within 30 m of B");
    }

    /// <summary>
    /// A person takes their squad's mark away, as a body tells it: an order of no kind, no place (NaN). It ended the
    /// recorded match's link, and all its bots with it (live 2026-12-27).
    /// </summary>
    [Fact]
    public void Taking_an_order_back_neither_stops_a_recorded_match_nor_leaves_the_order()
    {
        Simulation sim = Field();
        SimPlayer person = sim.AddPlayer(PlayerKind.Human, 0, new Vector2(20, 80));
        List<SimPlayer> bots = [.. Enumerable.Range(0, 7).Select(_ => sim.AddPlayer(PlayerKind.Bot, 0))];
        sim.HumansSit = true;
        sim.Interacts = Posts(55, 125, 80);
        DirectoryInfo folder = Directory.CreateTempSubdirectory("bb-order-back-");
        try
        {
            World world = Run(sim, 40, sim.BuildObjectives(), (t, s, w) =>
            {
                if (t == 0)
                {
                    s.Queue(Unit(person, 3, Ranks.SquadLeader));
                    foreach (SimPlayer b in bots)
                        s.Queue(Unit(b, 3, Ranks.Member));
                }
                if (t == 10)
                    s.Queue(OrderTo(person, 3, 11));
                if (t == 20)
                    Assert.All(w.Agents, a => Assert.True(w.Shooter.SquadOrderSiteOf(a) >= 0));
                if (t is 20 or 25) // twice: the second is the same again
                    s.Queue(new() { Kind = EventKind.Order, A = person.Id, B = 3, X = float.NaN, Y = float.NaN, Z = float.NaN, Value = OrderKinds.Cancel });
            }, recordTo: folder.FullName);
            Assert.True(world.Stats.Faults == 0, world.LastFault);
            Assert.Equal(2, world.Stats.Orders);
            Assert.All(world.Agents, a => Assert.Equal(-1, world.Shooter.SquadOrderSiteOf(a)));
            world.Close();
        }
        finally
        {
            folder.Delete(true);
        }
    }

    /// <summary>
    /// Bot leaders appointed by the body (SandboxLeaders) give orders, their
    /// squads take them, and the orders go out as ability commands the body
    /// shows (the sandbox's echo comes back as order events).
    /// </summary>
    [Fact]
    public void Bot_leaders_the_body_appoints_order_their_squads_and_the_body_shows_it()
    {
        Simulation sim = Field();
        sim.Leaders = new SandboxLeaders(1);
        for (int i = 0; i < 32; i++)
            sim.AddPlayer(PlayerKind.Bot, 0);
        sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(150, 150));
        sim.Interacts = Posts(55, 125, 80);
        World world = Run(sim, 30 * 120, sim.BuildObjectives(), (t, s, w) =>
        {
            if (t == 0)
                s.Leaders!.Appoint(s, null);
        });
        Assert.Equal(4, sim.Leaders.Places.Values.Count(p => p.Rank >= Ranks.SquadLeader));
        Assert.Single(sim.Leaders.Places.Values, p => p.Rank == Ranks.PlatoonLeader);
        Assert.True(world.Stats.BotOrders > 0);
        Assert.True(sim.Leaders.Orders + sim.Leaders.PlatoonOrders > 0, "no order reached the body");
        Assert.True(world.Agents.Count(a => world.Shooter.SquadOrderSiteOf(a) >= 0) >= 16,
            $"most squads have an order: {world.Agents.Count(a => world.Shooter.SquadOrderSiteOf(a) >= 0)}; ranks {string.Join(",", world.Agents.Select(a => a.Social.Rank))}; "
            + $"init {string.Join(",", world.Agents.Where(a => a.Social.Rank > 0).Select(a => a.P.Initiative.ToString("F2")))}; faults {world.Stats.Faults} {world.LastFault}; orders {world.Stats.Orders}");
    }

    /// <summary>
    /// A platoon leader who reads the fight spreads its squads over what is
    /// needed; one who does not sends them all to one place. Same match, the
    /// platoon leader chosen from the best and the worst readers.
    /// </summary>
    [Fact]
    public void A_good_platoon_leader_spreads_the_squads_and_a_poor_one_sends_them_all_to_one_place()
    {
        int Spread(bool good)
        {
            Simulation sim = Field();
            for (int i = 0; i < 32; i++)
                sim.AddPlayer(PlayerKind.Bot, 0);
            sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(150, 150));
            GoalsMessage objectives = TwoHeld(55, 125, 80);
            Agent? chosen = null;
            World world = Run(sim, 30 * 90, objectives, (t, s, w) =>
            {
                if (t != 0)
                    return;
                // The platoon leader: the best (or worst) reader with some initiative.
                chosen = w.Agents.Where(a => a.P.Initiative > 0.3f).OrderBy(a => good ? -a.P.ReadsFight : a.P.ReadsFight).First();
                int k = 0;
                foreach (Agent a in w.Agents)
                {
                    int squad = k++ / 8;
                    SimPlayer p = s.Players[a.Slot];
                    // Squad leaders with no initiative of their own, so the platoon's orders are what the squads work to.
                    s.Queue(Unit(p, squad, a == chosen ? Ranks.PlatoonLeader : Ranks.Member));
                }
            }, seed: 6);
            Assert.NotNull(chosen);
            HashSet<int> sites = [.. world.Agents.Select(world.Shooter.SquadOrderSiteOf).Where(x => x >= 0)];
            return sites.Count;
        }
        Assert.Equal(2, Spread(good: true));
        Assert.Equal(1, Spread(good: false));
    }

    /// <summary>
    /// A leader with a strike calls it on a cluster of enemies it knows of, and
    /// a careful striker does not call it where its own men are. Enemies stand
    /// still in a clump in the open in front of a squad leader.
    /// </summary>
    [Fact]
    public void A_strike_lands_on_a_seen_cluster_and_a_careful_leader_keeps_it_off_its_own_men()
    {
        (int Enemies, int Friends, int Strikes) Play(bool friendsInIt, ulong seed)
        {
            Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5);
            sim.Leaders = new SandboxLeaders(2);
            SimPlayer leader = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 32), yaw: 0);
            List<SimPlayer> clump = [.. Enumerable.Range(0, 5).Select(i => sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(34 + 2 * (i % 3), 30 + 2 * (i / 3)), yaw: MathF.PI))];
            if (friendsInIt)
                sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(36, 35), yaw: MathF.PI);
            Agent? me = null;
            int maxSeen = 0;
            World world = Run(sim, 30 * 60, new GoalsMessage(), (t, s, w) =>
            {
                if (t == 0)
                {
                    s.Leaders!.Appoint(s, null);
                    me = w.Agents[0];
                }
                // The leader's gun is empty: the clump stays standing for it to see.
                foreach (SimPlayer d in clump)
                    d.Health = 1000;
                if (me is not null)
                    maxSeen = Math.Max(maxSeen, me.Perception.Tracks.Count(x => x.State == TrackState.Visible));
            }, seed: seed, afterStep: s =>
            {
                // A clump in a fight is noisy: it fires (and so is seen and heard).
                foreach (SimPlayer d in clump)
                    d.FiredThisTick = true;
            });
            Assert.NotNull(me);
            Assert.True(friendsInIt || sim.Leaders.StrikesCalled > 0, $"seen {maxSeen} leader at {leader.Position} alive {leader.Alive} clump {clump[0].Position} {clump[0].Alive} rank {me!.Social.Rank} faults {world.Stats.Faults} {world.LastFault} strikes {world.Stats.Strikes} init {me.P.Initiative} sense {me.P.StrikeSense} tracks {string.Join(",", me.Perception.Tracks.Select(t => t.State))}");
            return (sim.Leaders.StrikeEnemiesUnder, sim.Leaders.StrikeOwnUnder, sim.Leaders.StrikesCalled);
        }
        ulong standard = Enumerable.Range(4001, 1000).Select(i => (ulong)i)
            .First(w => Persona.Generate(w * 1000003UL + 17) is { StrikeSense: < 0.28f, Savvy: >= 0.25f, Initiative: >= 0.4f });
        (int enemies, int friends, int strikes) = Play(friendsInIt: false, seed: standard);
        Assert.True(strikes >= 1, "no strike called on a clump in plain view");
        Assert.True(enemies >= 3 * strikes, $"{enemies} enemies under {strikes} strikes");
        Assert.Equal(0, friends);
        // A careful striker (the world seed that seats one in slot 0) with its own man in the clump holds off.
        ulong careful = Enumerable.Range(4001, 400).Select(i => (ulong)i)
            .First(w => Persona.Generate(w * 1000003UL + 17) is { StrikeSense: > 0.75f });
        (_, int own, _) = Play(friendsInIt: true, seed: careful);
        Assert.Equal(0, own);
    }

    /// <summary>
    /// When leaders with a clump of enemies in plain view ask for strikes, seconds. The wait after one is their
    /// platoon's, or the side's where the game has none (2026-12-28; it was always the side's).
    /// </summary>
    private static List<(double At, int Leader)> StrikesOf(ulong seed, int seconds, params int[] platoons)
    {
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5);
        sim.Leaders = new SandboxLeaders(2);
        List<SimPlayer> leaders = [.. platoons.Select((_, i) => sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 26 + 3 * i), yaw: 0))];
        List<SimPlayer> clump = [.. Enumerable.Range(0, 5).Select(i => sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(34 + 2 * (i % 3), 30 + 2 * (i / 3)), yaw: MathF.PI))];
        List<(double, int)> asked = [];
        double[] seen = new double[platoons.Length];
        World world = Run(sim, 30 * seconds, new GoalsMessage(), (t, s, w) =>
        {
            if (t == 0)
                for (int i = 0; i < leaders.Count; i++)
                    s.Queue(Unit(leaders[i], i, Ranks.PlatoonLeader, platoons[i]));
            foreach (SimPlayer d in clump)
                d.Health = 1000;
            for (int i = 0; i < leaders.Count; i++)
            {
                // Their own reload is not what is asked here.
                if (w.Agents[i].Social.StrikeAskedAt > seen[i])
                    asked.Add((seen[i] = w.Agents[i].Social.StrikeAskedAt, i));
                Array.Clear(w.Agents[i].Social.AbilityReadyAt);
            }
        }, seed: seed, afterStep: s =>
        {
            foreach (SimPlayer d in clump)
                d.FiredThisTick = true;
            foreach (SimPlayer l in leaders)
                l.Health = 1000;
        });
        world.Close();
        return asked;
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 0)]
    [InlineData(-1, -1)] // no platoons: the side's wait
    public void A_platoon_waits_for_its_own_strikes_only(int one, int two)
    {
        int apart = 0, close = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            List<(double At, int Leader)> asked = StrikesOf(seed, 120, one, two);
            for (int i = 1; i < asked.Count; i++)
                _ = asked[i].At - asked[i - 1].At < SandboxLeaders.SharedCooldownS - 0.1 ? close++ : apart++;
        }
        TestContext.Current.SendDiagnosticMessage($"platoons {one} and {two}: {close} strikes soon after the last, {apart} later");
        if (one == two)
            Assert.True(close == 0 && apart >= 6, $"{close} within the shared wait, {apart} after it");
        else
            Assert.True(close >= 3, $"only {close} strikes within another platoon's wait, {apart} after it");
    }

    /// <summary>Leaders waiting on the shared cooldown do not all call the moment it ends: the times between strikes spread (live 2026-12-27, 75 and 84 in a hundred came within 22 s of the last, with a wait of 20).</summary>
    [Fact]
    public void Strikes_do_not_come_by_the_clock()
    {
        List<double> gaps = [];
        for (ulong seed = 1; seed <= 6; seed++)
        {
            List<(double At, int Leader)> asked = StrikesOf(seed, 300, 0, 0, 0, 0);
            gaps.AddRange(Enumerable.Range(1, Math.Max(0, asked.Count - 1)).Select(i => asked[i].At - asked[i - 1].At));
        }
        int atOnce = gaps.Count(g => g <= SandboxLeaders.SharedCooldownS + 2);
        TestContext.Current.SendDiagnosticMessage($"{gaps.Count} gaps, {atOnce} at once; median {gaps.Order().ElementAt(gaps.Count / 2):F1} s, {gaps.Order().ElementAt(gaps.Count / 10):F1} to {gaps.Order().ElementAt(gaps.Count * 9 / 10):F1}");
        Assert.True(gaps.Count >= 24, $"only {gaps.Count} strikes after another");
        Assert.True(atOnce <= gaps.Count * 0.45, $"{atOnce} of {gaps.Count} within 2 s of the wait's end");
        Assert.True(gaps.Order().ElementAt(gaps.Count * 9 / 10) - gaps.Order().ElementAt(gaps.Count / 10) >= 5, "all much the same");
    }

    /// <summary>
    /// A whole fight, both sides with leaders: strikes get called and land on
    /// enemies, and the ones that land on the caller's own men are the careless
    /// strikers' (or men who walked in after the call) — rarely a careful one's.
    /// Whether good strikers out-strike poor ones is measured on real levels,
    /// where enemies hold posts; on an open
    /// field everyone keeps moving and the two come out alike.
    /// </summary>
    [Fact]
    public void Strikes_in_a_battle_land_on_enemies_and_rarely_on_their_own_men()
    {
        Simulation sim = Field(200);
        sim.Leaders = new SandboxLeaders(3);
        for (int i = 0; i < 64; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = Run(sim, 30 * 300, new GoalsMessage(), (t, s, w) =>
        {
            if (t == 0)
                s.Leaders!.Appoint(s, null);
        });
        List<(float Sense, int Enemies, int Friends)> log = world.Shooter.StrikeLog;
        Assert.True(log.Count >= 6, $"only {log.Count} strikes");
        Assert.True(log.Average(l => l.Enemies) >= 1, $"{log.Average(l => l.Enemies):F1} enemies a strike");
        int carefulOnOwn = log.Count(l => l.Friends > 0 && l.Sense >= 0.3f);
        Assert.True(carefulOnOwn <= log.Count / 5, $"{carefulOnOwn} of {log.Count} careful strikes had own men under");
    }

    /// <summary>
    /// An appointed squad leader whose persona happened to roll Initiative &lt; 0.1
    /// still forwards its platoon leader's active order to its squad instead of
    /// going permanently silent.
    /// </summary>
    [Fact]
    public void Low_initiative_appointed_squad_leader_forwards_platoon_order()
    {
        ulong lowInitSeed = 1;
        while (true)
        {
            if (Persona.Generate(lowInitSeed * 1000003UL + 17).Initiative < 0.1f)
                break;
            lowInitSeed++;
        }

        Simulation sim = Field();
        SimPlayer sl = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 80));
        SimPlayer member = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(22, 80));
        SimPlayer pl = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(18, 80));
        sim.Interacts = Posts(55, 125, 80);

        List<CommandRecord> commands = [];
        Manifest manifest = sim.BuildManifest();
        manifest.KitCatalog.RemoveAll(k => k.SlotKind == SlotKinds.LeaderAbility);
        manifest.KitCatalog.AddRange(SandboxLeaders.Abilities);
        World world = new(1, manifest, sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = lowInitSeed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());

        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < 15 * Simulation.TickHz; t++)
        {
            if (t == 0)
            {
                sim.Queue(Unit(sl, 0, Ranks.SquadLeader));
                sim.Queue(Unit(member, 0, Ranks.Member));
                sim.Queue(Unit(pl, 0, Ranks.PlatoonLeader));
            }
            if (t == 2 * Simulation.TickHz)
                sim.Queue(OrderTo(pl, 0, 11));
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            for (int i = 0; i < act.CommandCount; i++)
                commands.Add(act.Commands[i]);
            sim.ApplyAct(act);
        }

        Agent slAgent = world.Agents[0];
        Assert.True(slAgent.P.Initiative < 0.1f);
        Assert.True(commands.Any(c => c.Slot == sl.Slot && c.Kind == CommandKind.Ability && c.Id == KitEntrySpec.FirstLeaderId + 200 && c.TargetEntity == (OrderKinds.ObjectiveFlag | 11u)),
            $"commands: [{string.Join(", ", commands.Select(c => $"{c.Slot}:{c.Kind}:{c.Id}:{c.TargetEntity:X}"))}]");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// Having a vehicle-only reveal ability ("mark vehicle") in the manifest does
    /// not starve a point-targeted reveal ability ("recon UAV" / "sensor").
    /// </summary>
    [Fact]
    public void Point_reveal_ability_is_used_without_starvation_by_entity_reveal()
    {
        Simulation sim = Field();
        SimPlayer sl = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 80), yaw: 0);
        SimPlayer enemy1 = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(40, 79), yaw: MathF.PI);
        SimPlayer enemy2 = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(42, 81), yaw: MathF.PI);
        sim.Interacts = Posts(55, 125, 80);

        Manifest manifest = sim.BuildManifest();
        manifest.KitCatalog.RemoveAll(k => k.SlotKind == SlotKinds.LeaderAbility);
        manifest.KitCatalog.Add(KitEntrySpec.ForLeader(id: 240, effect: EffectKinds.Order, target: "objective", rank: Ranks.SquadLeader, cooldownS: 1, label: "squad order"));
        manifest.KitCatalog.Add(KitEntrySpec.ForLeader(id: 242, effect: EffectKinds.Reveal, target: "entity", targets: ["vehicle"], rank: Ranks.SquadLeader, cooldownS: 10, label: "mark vehicle"));
        manifest.KitCatalog.Add(KitEntrySpec.ForLeader(id: 247, effect: EffectKinds.Reveal, target: "point", rank: Ranks.SquadLeader, cooldownS: 180, delayS: 11, durationS: 60, radiusM: 50, label: "recon UAV"));

        List<CommandRecord> commands = [];
        World world = new(1, manifest, sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 2 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());

        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < 20 * Simulation.TickHz; t++)
        {
            if (t == 0)
                sim.Queue(Unit(sl, 0, Ranks.SquadLeader));
            sim.Step();
            enemy1.FiredThisTick = true;
            enemy2.FiredThisTick = true;
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            for (int i = 0; i < act.CommandCount; i++)
                commands.Add(act.Commands[i]);
            sim.ApplyAct(act);
        }

        Assert.Contains(commands, c => c.Kind == CommandKind.Ability && c.Id == 247);
        Assert.Equal(0, world.Stats.Faults);
    }
}

