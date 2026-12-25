using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>A side shares its players out over what it wants done (V2-J, Mind/TeamPlanner.cs), whatever kind of game says what that is.</summary>
public sealed class TeamPlannerTests
{
    private const int Hz = 30;

    /// <summary>A kind of game that only says what its side wants: a list of slots, and, if it cares, who suits them, where they are and what they were ordered to.</summary>
    private sealed class MockModule(string id, byte mode = MockModule.Mode, bool squads = false) : IGenreModule
    {
        public const byte Mode = 40;
        public List<TeamObjectiveSlot> Slots = [];
        public Func<Agent, TeamObjectiveSlot, float>? Suits;
        public Func<Agent, int?>? Ordered;
        public string Id => id;
        public bool TeamsBySquad(WorldContext ctx) => squads;
        public bool Matches(Manifest manifest) => true;
        public object? CreateAgentState(Agent a) => null;
        public void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals) { }
        public void OnEvent(WorldContext ctx, in EventRecord ev) { }
        public void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates) { }
        public bool OwnsControlMode(byte modeId, in ControlContract contract) => modeId == mode;
        public void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act) { }
        public void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots)
        {
            if (team == 0)
                slots.AddRange(Slots);
        }

        public void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
        {
            for (int i = 0; i < slots.Length; i++)
                fits[i] = new TeamFit(Suits?.Invoke(a, slots[i]) ?? 1f, Vector2.Distance(ctx.PositionOf(a.EntityIndex), new Vector2(slots[i].Anchor.X, slots[i].Anchor.Y)));
        }

        public int? TeamOrderOf(WorldContext ctx, Agent a) => Ordered?.Invoke(a);

        /// <summary>Where it last went: who will not go elsewhere is still there.</summary>
        private readonly Dictionary<int, int> _at = [];
        public int? TeamGoalOf(WorldContext ctx, Agent a)
        {
            if (a.Mind.TeamAssignment is { } t)
                _at[a.Slot] = t.GoalId;
            return _at.TryGetValue(a.Slot, out int at) ? at : null;
        }

        /// <summary>Once a tick, so that a place noticed is a place gone to.</summary>
        public void Note(Agent a) => TeamGoalOf(null!, a);
    }

    /// <summary>So many of one side standing about in a game of the module's.</summary>
    private sealed class Stand
    {
        public readonly World World;
        public readonly MockModule Game;
        private readonly ObserveFrame _seen = new();
        private readonly ActFrame _act = new();
        private uint _tick;
        /// <summary>Which control mode each is in.</summary>
        public Func<int, byte> ModeOf = _ => MockModule.Mode;

        public Stand(string id, int bots, ulong seed, bool allGo = true, bool enabled = true, MockModule? second = null, bool squads = false)
        {
            GridMap map = MapGenerator.Generate(3, 128, buildings: false);
            MockModule game = Game = new MockModule(id, squads: squads);
            TuningProfile tuning = new() { TeamPlanner = { Enabled = enabled } };
            if (allGo)
                (tuning.TeamPlanner.IgnoreLoner, tuning.TeamPlanner.IgnoreVibing, tuning.TeamPlanner.IgnoreMost) = (0, 0, 0);
            BrainOptions options = new() { Seed = seed, ForceFullFidelity = true, Tuning = tuning };
            options.Modules.Add(() => game);
            if (second is not null)
                options.Modules.Add(() => second);
            World = new World(1, new Manifest
            {
                Title = id, Build = "1", TickHz = Hz, LookOutput = "stick",
                Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
                Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
                Controls = [new() { ModeId = MockModule.Mode, Name = "mock", Locomotion = "mock", Aiming = AimingKinds.None, Actions = ["a"] },
                    .. second is null ? Array.Empty<ControlContract>() : [new() { ModeId = MockModule.Mode + 1, Name = "second", Locomotion = "mock", Aiming = AimingKinds.None, Actions = ["a"] }]],
            }, map, options);
            for (int i = 0; i < bots; i++)
                World.AddAgent(i, 0);
            foreach (Agent a in World.Agents) // nobody is with anybody, but as a test says
                (a.Social.Party, a.Social.LoneWolf) = (-1, false);
        }

        public double Now => _tick / (double)Hz;
        public TeamAssignment? Of(Agent a) => a.Mind.TeamAssignment;
        public int At(int goal) => World.Agents.Count(a => Of(a)?.GoalId == goal);

        public void Play(double seconds, Action? each = null)
        {
            for (int t = 0; t < seconds * Hz; t++)
            {
                _tick++;
                (_seen.Tick, _seen.TimeMs, _seen.EntityCount, _seen.AgentCount) = (_tick, (uint)(_tick * 1000L / Hz), 0, 0);
                foreach (Agent a in World.Agents)
                {
                    _seen.Entities[_seen.EntityCount++] = new EntityRecord { Id = 100 + (uint)a.Slot, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 40 + 2 * a.Slot, Y = 64, Health = 254 };
                    _seen.Agents[_seen.AgentCount++] = new AgentRecord { Slot = (ushort)a.Slot, Entity = 100 + (uint)a.Slot, ControlMode = (ControlMode)ModeOf(a.Slot) };
                }
                World.Tick(_seen, _act);
                World.Agents.ToList().ForEach(Game.Note);
                each?.Invoke();
            }
            Assert.True(World.Stats.Faults == 0, World.LastFault);
        }
    }

    private static TeamObjectiveSlot Slot(int goal, float x, float priority = 1, int count = 0, bool urgent = false) => new(goal, new Vector3(x, 64, 0), priority, count, urgent);

    [Fact]
    public void Two_places_worth_the_same_get_half_each_and_friends_stay_together()
    {
        for (ulong seed = 1; seed <= 12; seed++)
        {
            Stand s = new("mock", 16, seed);
            foreach (int i in (int[])[1, 6, 9, 14])
                s.World.Agents[i].Social.Party = 3;
            s.Game.Slots = [Slot(71, 36), Slot(72, 80)]; // nearly everybody is nearer the second
            s.Play(12);
            Assert.InRange(s.At(71), 7, 9);
            Assert.Equal(16, s.At(71) + s.At(72));
            Assert.Single(s.World.Agents.Where(a => a.Social.Party == 3).Select(a => s.Of(a)!.Value.GoalId).Distinct());
            Dictionary<int, int?> held = s.World.Agents.ToDictionary(a => a.Slot, a => s.Of(a)?.GoalId);
            s.Play(45);
            Assert.All(s.World.Agents, a => Assert.Equal(held[a.Slot], s.Of(a)?.GoalId)); // and nobody is sent to and fro
        }
    }

    /// <summary>One of two places cannot wait: people leave the other for it, each as it notices; those here for the fun of it mostly do not.</summary>
    [Fact]
    public void What_cannot_wait_calls_people_away_each_in_its_own_time()
    {
        int[] asked = new int[3], ignored = new int[3];
        double late = 0;
        int went = 0;
        for (ulong seed = 1; seed <= 25; seed++)
        {
            Stand s = new("mock", 24, seed);
            s.Game.Slots = [Slot(1, 40), Slot(2, 80)];
            s.Play(35);
            TeamPlannerTuning t = s.World.Tuning.TeamPlanner;
            (t.IgnoreLoner, t.IgnoreVibing, t.IgnoreMost) = (0.6f, 0.6f, 0.45f);
            List<Agent> there = [.. s.World.Agents.Where(a => s.Of(a)?.GoalId == 1)];
            Assert.InRange(there.Count, 11, 13);
            int Kind(Agent a) => a.Slot % 3; // here for the fun of it, a loner, one of the rest
            foreach (Agent a in s.World.Agents)
            {
                (a.Wants.Motive, a.Wants.JobOnly) = (Kind(a) == 0 ? MatchMotivation.JustVibing : MatchMotivation.PlayToWin, false);
                a.Social.LoneWolf = Kind(a) == 1;
            }
            double flip = s.Now;
            s.Game.Slots = [Slot(1, 40), Slot(2, 80, priority: 3, urgent: true)];
            Dictionary<int, double> took = [];
            s.Play(12, () =>
            {
                foreach (Agent a in there)
                    if (s.Of(a)?.GoalId == 2)
                        took.TryAdd(a.Slot, s.Now - flip);
            });
            foreach (Agent a in there)
            {
                bool refused = a.Mind.GoesItsOwnWay, goes = took.ContainsKey(a.Slot);
                asked[Kind(a)] += refused || goes ? 1 : 0;
                ignored[Kind(a)] += refused ? 1 : 0;
                if (goes)
                    Assert.InRange(took[a.Slot], 0.7 * a.Mind.HudAttentionDelayS, 1.3 * a.Mind.HudAttentionDelayS + 1.2);
            }
            went += took.Count;
            if (took.Count > 1)
                late += took.Values.Max() - took.Values.Min();
        }
        Assert.True(went >= 25 * 4, $"{went} went, of 6 wanted each time");
        float Share(int k) => (float)ignored[k] / asked[k];
        Assert.InRange(Share(0), 0.45f, 0.75f);
        Assert.InRange(Share(1), 0.45f, 0.75f);
        Assert.True(Share(2) < 0.35f, $"{Share(2):F2} of the rest did as they liked");
        Assert.True(late / 25 > 1.2, $"all within {late / 25:F1} s");
    }

    /// <summary>The same planner, no kind of game of its own: three lanes of five players with room for two, one and two.</summary>
    [Fact]
    public void A_game_of_lanes_gets_them_filled_with_friends_in_the_lane_for_two()
    {
        for (ulong seed = 1; seed <= 10; seed++)
        {
            Stand s = new("lanes", 5, seed);
            s.World.Agents[1].Social.Party = s.World.Agents[4].Social.Party = 0;
            s.Game.Slots = [Slot(1, 20, count: 2), Slot(2, 64, count: 1), Slot(3, 110, count: 2)];
            s.Play(8);
            string who = $"seed {seed}: " + string.Join(" ", s.World.Agents.Select(a => $"{a.Slot}/p{a.Social.Party}/{a.Social.LoneWolf}/{s.Of(a)?.GoalId}"));
            Assert.True((s.At(1), s.At(2), s.At(3)) == (2, 1, 2), who);
            Assert.True(s.Of(s.World.Agents[1])?.GoalId == s.Of(s.World.Agents[4])?.GoalId, who);
        }
    }

    /// <summary>Two switches that open a door together: one player to each, and the others are left to what they like.</summary>
    [Fact]
    public void A_game_of_switches_gets_one_player_to_each_of_a_pair()
    {
        for (ulong seed = 1; seed <= 10; seed++)
        {
            Stand s = new("switches", 4, seed);
            s.Game.Suits = (a, _) => a.Slot == 2 ? 0f : 1f; // one has not got there yet
            s.Game.Slots = [Slot(501, 30, count: 1), Slot(502, 90, count: 1)];
            s.Play(8);
            Assert.Equal((1, 1), (s.At(501), s.At(502)));
            Assert.Null(s.Of(s.World.Agents[2]));
            s.Game.Slots = []; // the door is open
            s.Play(2);
            Assert.All(s.World.Agents, a => Assert.Null(s.Of(a)));
        }
    }

    [Fact]
    public void An_order_goes_before_the_plan_and_the_rest_are_shared_out_round_it()
    {
        Stand s = new("mock", 12, 4);
        s.Game.Slots = [Slot(1, 40), Slot(2, 80)];
        s.Game.Ordered = a => a.Slot < 5 ? 2 : null;
        s.Play(10);
        Assert.All(s.World.Agents.Take(5), a => Assert.True(s.Of(a) is { GoalId: 2, IsFormalOrder: true }));
        Assert.InRange(s.At(2), 5, 7);
        Assert.InRange(s.At(1), 5, 7);
    }

    [Fact]
    public void Off_nobody_is_asked_anything()
    {
        Stand s = new("mock", 8, 2, enabled: false);
        s.Game.Slots = [Slot(1, 40), Slot(2, 80)];
        s.Play(10);
        Assert.All(s.World.Agents, a => Assert.Null(s.Of(a)));
        Assert.Equal(0, s.World.Stats.TeamAsked + s.World.Stats.TeamIgnored + s.World.Stats.TeamAssignments);
    }

    /// <summary>Two kinds of game in one match, one sent by squads and one player by player: each is asked for what its own hands are in, and nobody for the other's.</summary>
    [Fact]
    public void Two_kinds_of_game_at_once_plan_for_their_own_players()
    {
        MockModule second = new("cars", MockModule.Mode + 1);
        Stand s = new("zones", 16, 5, second: second, squads: true) { ModeOf = slot => (byte)(slot < 4 ? MockModule.Mode + 1 : MockModule.Mode) };
        s.Game.Slots = [Slot(1, 40), Slot(2, 80)];
        second.Slots = [Slot(-7, 60, count: 1)];
        s.Play(15);
        Assert.Equal(1, s.World.Agents.Take(4).Count(a => s.Of(a)?.GoalId == -7));
        Assert.All(s.World.Agents.Take(4), a => Assert.True(s.Of(a)?.GoalId is null or -7));
        Assert.All(s.World.Agents.Skip(4), a => Assert.True(s.Of(a)?.GoalId is null or 1 or 2));
        Assert.True(s.At(1) + s.At(2) >= 6, $"{s.At(1)} and {s.At(2)} of 12");
    }

    /// <summary>Friends keep together only as far as there is room: a party of three before two switches does not all wait at one.</summary>
    [Fact]
    public void Friends_split_up_where_only_one_is_wanted()
    {
        Stand s = new("switches", 3, 1);
        foreach (Agent a in s.World.Agents)
            a.Social.Party = 0;
        s.Game.Slots = [Slot(1, 40, count: 1), Slot(2, 80, count: 1)];
        s.Play(8);
        Assert.Equal((1, 1), (s.At(1), s.At(2)));
    }

    /// <summary>Asking the same again every second makes nothing new in memory once a side is settled.</summary>
    [Fact]
    public void A_settled_side_costs_no_memory()
    {
        Stand s = new("mock", 24, 3);
        s.Game.Slots = [Slot(1, 40), Slot(2, 80)];
        s.Play(6);
        s.World.Mind.Teams.Update();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
            s.World.Mind.Teams.Update();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // ---- the brain's own kinds of game ----

    /// <summary>A side with three objectives to take, on foot: spread over them, and nobody sent where it has no business.</summary>
    [Fact]
    public void Shooters_are_shared_out_over_their_objectives()
    {
        int worst = 0, asked = 0, followed = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            Simulation sim = new(MapGenerator.Generate(3, 160, buildings: false), seed);
            for (int i = 0; i < 24; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30 + 2 * (i % 8), 30 + 3 * (i / 8)));
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            GoalsMessage goals = new();
            Vector2[] at = [new(120, 40), new(40, 120), new(120, 120)];
            for (int i = 0; i < 3; i++)
                goals.Goals.Add(new InteractTargetGoal { Id = 50 + i, X = at[i].X, Y = at[i].Y, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] });
            world.SetGoals(goals);
            ObserveFrame observe = new();
            ActFrame act = new();
            for (int t = 0; t < Hz * 25; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                world.Tick(observe, act);
                sim.ApplyAct(act);
            }
            Assert.True(world.Stats.Faults == 0, world.LastFault);
            Agent[] playing = [.. world.Agents.Where(a => a.Objectives.Role is Role.Attacker or Role.Defender)];
            worst = Math.Max(worst, Enumerable.Range(0, 3).Max(i => playing.Count(a => a.Objectives.Site == i)));
            foreach (Agent a in playing)
                if (a.Mind.TeamAssignment is { } t && a.Mind.CompanyLead is null)
                {
                    asked++;
                    followed += world.Shooter.SiteIdOf(a.Objectives.Site) == t.GoalId ? 1 : 0;
                }
        }
        Assert.True(worst <= 12, $"{worst} of about 21 at one of three");
        Assert.True(asked > 40 && followed >= 0.9f * asked, $"{followed} of {asked} play what was asked of them");
    }

    /// <summary>Three zones to hold: they are shared out by squads, twice as many to what is not theirs, and nobody is sent back and forth.</summary>
    [Fact]
    public void Squads_are_sent_to_zones_as_one()
    {
        Simulation sim = new(MapGenerator.Generate(5, 160), 5);
        for (int i = 0; i < 48; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        Assert.Equal(3, world.Ctx.Zones.Length);
        ObserveFrame observe = new();
        ActFrame act = new();
        for (int t = 0; t < Hz * 10; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        foreach (var side in world.Ctx.Squads.Where(s => s.Members.Count > 0).GroupBy(s => s.Team))
            Assert.Equal(Math.Min(3, side.Count()), side.Select(s => s.Zone).Distinct().Count());
        Agent[] heeding = [.. world.Agents.Where(a => a.Mind.TeamAssignment is not null)];
        Assert.True(heeding.Length >= 24, $"{heeding.Length} of 48 go along");
        Assert.All(heeding, a => Assert.Equal(world.Ctx.Squads[a.Social.Squad].Zone, a.Objectives.Zone));
        Assert.All(world.Agents.Where(a => a.Social.LoneWolf), a => Assert.Null(a.Mind.TeamAssignment));
    }

    /// <summary>Everybody stands at the first of three objectives to take. Who is alive is not called off it for another no more urgent; who is dead may be sent there.</summary>
    [Fact]
    public void Nobody_is_called_off_an_objective_halfway_for_one_no_more_urgent()
    {
        Simulation sim = new(MapGenerator.Generate(3, 160, buildings: false), 2);
        for (int i = 0; i < 24; i++)
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30 + 2 * (i % 8), 30 + 3 * (i / 8)));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 2 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        GoalsMessage goals = new();
        Vector2[] at = [new(120, 40), new(40, 120), new(120, 120)];
        for (int i = 0; i < 3; i++)
            goals.Goals.Add(new InteractTargetGoal { Id = 50 + i, X = at[i].X, Y = at[i].Y, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] });
        world.SetGoals(goals);
        ObserveFrame observe = new();
        ActFrame act = new();
        sim.Step();
        sim.FillObserve(observe);
        world.Tick(observe, act);
        TeamObjectiveSlot[] slots = new TeamObjectiveSlot[3];
        List<TeamObjectiveSlot> asked = [];
        world.Shooter.UpdateTeamPlan(world.Ctx, 0, asked);
        asked.CopyTo(slots);
        int busy = 0, sent = 0;
        foreach (Agent a in world.Agents.Where(a => a.Objectives.Role == Role.Attacker))
        {
            a.Objectives.Site = 0;
            TeamFit[] alive = new TeamFit[3], dead = new TeamFit[3];
            world.Shooter.FitTeamSlots(world.Ctx, a, slots, alive);
            a.Alive = false;
            world.Shooter.FitTeamSlots(world.Ctx, a, slots, dead);
            a.Alive = true;
            busy += alive[0].Weight > 0 && alive[1].Weight == 0 && alive[2].Weight == 0 ? 1 : 0;
            sent += dead[1].Weight > 0 && dead[2].Weight > 0 ? 1 : 0;
        }
        int attackers = world.Agents.Count(a => a.Objectives.Role == Role.Attacker);
        Assert.True(attackers >= 8);
        Assert.Equal((attackers, attackers), (busy, sent));
    }

    /// <summary>The side's own objective is being taken off it: whoever is on the way to take another turns round for it only if it is nearer than that.</summary>
    [Fact]
    public void Attackers_turn_round_for_a_claim_only_when_it_is_nearer_than_where_they_are_going()
    {
        foreach (bool nearer in (bool[])[false, true])
        {
            Simulation sim = new(MapGenerator.Generate(3, 160, buildings: false), 2);
            for (int i = 0; i < 24; i++)
                sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30 + 2 * (i % 8), 30 + 3 * (i / 8)));
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 2 });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            GoalsMessage goals = new();
            Vector2 near = new(70, 40), far = new(130, 130);
            goals.Goals.Add(new InteractTargetGoal { Id = 50, X = nearer ? far.X : near.X, Y = nearer ? far.Y : near.Y, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] });
            goals.Goals.Add(new InteractTargetGoal { Id = 51, X = nearer ? near.X : far.X, Y = nearer ? near.Y : far.Y, Radius = 2.5f, OwnerTeam = 1, Progress = 0.4f, Requires = [] });
            world.SetGoals(goals);
            ObserveFrame observe = new();
            ActFrame act = new();
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, act);
            List<TeamObjectiveSlot> slots = [];
            world.Shooter.UpdateTeamPlan(world.Ctx, 0, slots);
            Assert.True(slots.Single(s => s.GoalId == 51).Urgent);
            int claimed = slots.FindIndex(s => s.GoalId == 51), called = 0, free = 0, attackers = 0;
            foreach (Agent a in world.Agents.Where(a => a.Objectives.Role == Role.Attacker))
            {
                attackers++;
                a.Objectives.Site = 0;
                TeamFit[] alive = new TeamFit[slots.Count], dead = new TeamFit[slots.Count];
                world.Shooter.FitTeamSlots(world.Ctx, a, slots.ToArray(), alive);
                a.Alive = false;
                world.Shooter.FitTeamSlots(world.Ctx, a, slots.ToArray(), dead);
                a.Alive = true;
                called += alive[claimed].Weight > 0 ? 1 : 0;
                free += dead[claimed].Weight > 0 ? 1 : 0;
            }
            Assert.True(attackers >= 8);
            Assert.Equal((nearer ? attackers : 0, attackers), (called, free));
        }
    }

    /// <summary>The one a party goes by is dead: a friend who is out there and busy decides, so nobody takes it off what it is doing.</summary>
    [Fact]
    public void Friends_are_not_called_away_because_the_one_they_go_by_is_dead()
    {
        Stand stand = new("lanes", 4, 5);
        foreach (Agent a in stand.World.Agents)
            (a.Social.Party, a.Social.LoneWolf) = (0, false);
        stand.Game.Slots = [Slot(1, 40), Slot(3, 45)];
        stand.Play(12);
        int busyAt = stand.Of(stand.World.Agents[0])!.Value.GoalId;
        Assert.All(stand.World.Agents, a => Assert.Equal(busyAt, stand.Of(a)?.GoalId));
        // Something urgent comes up, and nobody who is out there would leave for it; the dead have nothing better to do.
        stand.Game.Slots.Add(Slot(2, 100, priority: 20, urgent: true));
        stand.Game.Suits = (a, slot) => a.Alive && slot.GoalId == 2 ? 0f : 1f;
        foreach (Agent lead in stand.World.Agents)
        {
            lead.Alive = false;
            stand.World.Mind.Teams.Update();
            lead.Alive = true;
            Assert.All(stand.World.Agents, a => Assert.Equal(busyAt, (a.Task.Coming ?? a.Task.Taken)?.GoalId));
        }
        // With nobody out there, they may all be sent to it.
        foreach (Agent a in stand.World.Agents)
            a.Alive = false;
        stand.World.Mind.Teams.Update();
        Assert.All(stand.World.Agents, a => Assert.Equal(2, (a.Task.Coming ?? a.Task.Taken)?.GoalId));
    }

    /// <summary>In a race for a side, a teammate stays behind its side's first car now and then, and everybody still gets round.</summary>
    [Fact]
    public void Racers_cover_the_first_car_of_their_side()
    {
        long covered = 0;
        for (ulong seed = 1; seed <= 3; seed++)
        {
            (Simulation sim, World world) = VehicleArenas.Play(VehicleArenas.Track(), VehicleArenas.Grid(8), 8, 150, seed, VehicleArenas.Course(3));
            covered += world.Stats.RaceEscortTicks;
            Assert.Equal(0, world.Stats.Faults);
            Assert.True(sim.Racers.Values.Count(r => !float.IsNaN(r.FinishedAt)) >= 7, sim.Summary());
        }
        Assert.True(covered > 90, $"{covered} ticks");
    }
}
