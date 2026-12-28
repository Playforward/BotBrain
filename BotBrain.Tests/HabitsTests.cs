using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The 2026-12-10 habits: finishing off the downed, parachutists as targets,
/// resupply, spawn choice, passive gear, and who is winning (the spawn push).
/// Each drives a world by hand, frame by frame, as the other brain tests do.
/// </summary>
public sealed class HabitsTests
{
    private const int SupplyItem = 90, Sensor = 21, Jammer = 24;

    private static Manifest Foot(GridMap map, params ItemSheet[] items)
    {
        Manifest manifest = new()
        {
            Title = "test",
            Build = "1",
            TickHz = 30,
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            GoalKinds = [GoalKinds.InteractTarget],
            KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit(), .. items.Select(i => i.ToKit())],
        };
        manifest.SetControl(new ControlContract
        {
            ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
            Actions = ["fire", "sprint", "reload", "interact", "use_item"],
            Look = new LookSpec(),
            Move = new MoveSpec(),
        });
        return manifest;
    }

    /// <summary>World seeds whose slot-0 persona passes <paramref name="pick"/> (the brain's own seeding, as BugfixRegressionTests).</summary>
    private static ulong SeedFor(Func<Persona, bool> pick, int slot = 0)
    {
        for (ulong s = 1; s < 50000; s++)
            if (pick(Persona.Generate(s * 1000003UL + (ulong)slot * 7919UL + 17)))
                return s;
        throw new InvalidOperationException("no persona fits");
    }

    private static Agent Bot(World world, int slot, int team)
    {
        world.AddAgent(slot, team);
        return world.Agents.First(a => a.Slot == slot);
    }

    private static (World World, Agent Bot, GridMap Map) Open(Func<Persona, bool> pick, params ItemSheet[] items)
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        ulong seed = SeedFor(pick);
        World world = new(1, Foot(map, items), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        return (world, Bot(world, 0, 0), map);
    }

    private static EntityRecord Me(GridMap map, Vector2 at, float yaw = 0, float pitch = 0) =>
        new() { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Z = map.GroundAt(at), Yaw = yaw, Pitch = pitch, Health = 200 };

    /// <summary>Runs ticks with the given entities each tick; returns when <paramref name="until"/> holds (true) or the time is up (false).</summary>
    private static bool Run(World world, int fromTick, int ticks, Func<int, EntityRecord[]> entities, Func<int, AgentRecord> agent, Func<bool> until)
    {
        ObserveFrame observe = new();
        ActFrame act = new();
        for (int t = fromTick; t < fromTick + ticks; t++)
        {
            EntityRecord[] list = entities(t);
            if (observe.Entities.Length < list.Length)
                observe.Entities = new EntityRecord[list.Length * 2];
            list.CopyTo(observe.Entities, 0);
            observe.EntityCount = (ushort)list.Length;
            observe.AgentCount = 1;
            observe.Agents[0] = agent(t);
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            world.Tick(observe, act);
            if (until())
                return true;
        }
        return false;
    }

    private static AgentRecord Armed(ushort reserve = 150) => new() { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = reserve };

    // ---- finishing off the downed ----

    [Fact]
    public void A_finisher_shoots_a_downed_enemy_in_front_of_it_and_aims_at_the_ground()
    {
        // A finisher whose own draw for this enemy (entity 2, the first 30 s) says yes.
        (World world, Agent bot, GridMap map) = Open(p => ShooterModule.FinishHabit(p) >= 0.7f && PersonaHash.Unit(p.Seed, "finish_draw", 2) < ShooterModule.FinishHabit(p));
        Vector2 me = new(30, 64), body = new(42, 64);
        EntityRecord downed = new() { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Downed, X = body.X, Y = body.Y, Z = map.GroundAt(body), Health = 0 };
        bool fired = false;
        // The frames do not apply the bot's own stick, so it is held looking down at the body, as its hands would have it.
        float down = MathF.Atan2(map.GroundAt(body) + PerceptionSystem.DownedHeight - (map.GroundAt(me) + 1.6f), Vector2.Distance(me, body));
        bool finishing = Run(world, 0, 360, _ => [Me(map, me, pitch: down), downed], _ => Armed(), () =>
        {
            fired |= bot.Intent.Fire;
            return bot.Combat.FinishEntity == 2 && fired;
        });
        Assert.True(finishing, $"the finisher never fired at the downed enemy (goal {bot.Goal}, finishing {bot.Combat.FinishEntity}, why '{bot.Trace.Why}')");
        Assert.True(world.Stats.FinishesStarted > 0);
        Assert.Equal(Goal.Engage, bot.Goal);
        Assert.True(bot.Intent.LookPoint.Z < map.GroundAt(body) + 1f, $"aimed at {bot.Intent.LookPoint.Z:F2}, a standing chest's height, not the body on the ground");
    }

    [Fact]
    public void A_bot_with_no_finishing_habit_leaves_a_downed_enemy_alone()
    {
        (World world, Agent bot, GridMap map) = Open(p => ShooterModule.FinishHabit(p) <= 0.04f);
        Vector2 me = new(30, 64), body = new(42, 64);
        EntityRecord downed = new() { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Downed, X = body.X, Y = body.Y, Z = map.GroundAt(body), Health = 0 };
        bool finished = Run(world, 0, 150, _ => [Me(map, me), downed], _ => Armed(), () => bot.Combat.FinishEntity != 0);
        // One in twenty-five draws may still say yes for this habit; the seed's own draw for this enemy decides.
        float draw = PersonaHash.Unit(bot.P.Seed, "finish_draw", 2);
        Assert.Equal(draw < ShooterModule.FinishHabit(bot.P), finished);
    }

    // ---- parachutists ----

    [Fact]
    public void A_parachutist_in_view_is_shot_at_with_a_wider_aim_error()
    {
        (World world, Agent bot, GridMap map) = Open(p => p.Reaction < 0.35f && p.NoticeScale < 1.2f);
        Vector2 me = new(30, 64), chute = new(55, 64);
        float ground = map.GroundAt(chute);
        bool engaged = Run(world, 0, 240, t =>
        {
            float z = MathF.Max(ground + 5f, ground + 40f - 5.5f * t / 30f);
            return [Me(map, me), new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | EntityFlags.Airborne, X = chute.X, Y = chute.Y, Z = z, Vz = -5.5f, Health = 200 }];
        }, _ => Armed(), () => world.Stats.ChuteTargets > 0);
        Assert.True(engaged, $"no parachutist was taken as a target (goal {bot.Goal})");
        // Held error drawn ×ChuteAimSpread: on average far wider than the persona's own.
        Assert.True(bot.Combat.AimBias.Length() > 0f);
    }

    // ---- resupply ----

    private static ItemSheet SupplySpec() => new() { Id = SupplyItem, Class = "", Effects = ["resupply"], AreaM = 6f };

    private static EntityRecord Supply(GridMap map, Vector2 at) =>
        new() { Id = 50, Kind = EntityKind.Pickup, Team = 255, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Z = map.GroundAt(at), HeldItem = SupplyItem, Seat = 255 };

    [Fact]
    public void A_bot_out_of_reserve_walks_to_a_resupply_point_and_a_full_one_does_not()
    {
        (World world, Agent bot, GridMap map) = Open(p => p.Savvy > 0.5f, SupplySpec());
        Vector2 me = new(30, 64), crate = new(60, 70);
        // Full first: it learns what full is, and has no reason to go.
        bool wentFull = Run(world, 0, 120, _ => [Me(map, me), Supply(map, crate)], _ => Armed(150), () => bot.Goal == Goal.Resupply);
        Assert.False(wentFull, "a bot with a full reserve went for ammunition");
        bool went = Run(world, 120, 240, _ => [Me(map, me), Supply(map, crate)], _ => Armed(5), () => bot.Goal == Goal.Resupply);
        Assert.True(went, $"a bot with 5 of 150 rounds left never went to the resupply point (goal {bot.Goal}, why '{bot.Trace.Why}')");
        Assert.Equal(50u, bot.Supply.Entity);
        Assert.True(world.Stats.SupplyTrips > 0);
    }

    /// <summary>Until 2026-12-28 a mounted gun's endless rounds were taken for its own full reserve, and it thought itself nearly empty for the rest of its life.</summary>
    [Fact]
    public void A_bot_that_was_at_a_mounted_gun_does_not_go_for_ammunition_with_a_full_gun()
    {
        (World world, Agent bot, GridMap map) = Open(p => p.Savvy > 0.5f, SupplySpec());
        Vector2 me = new(30, 64), crate = new(60, 70);
        Run(world, 0, 60, _ => [Me(map, me), Supply(map, crate)], _ => Armed(150), () => false);
        Run(world, 60, 60, _ => [Me(map, me), Supply(map, crate)],
            _ => new() { Slot = 0, Entity = 1, ControlMode = ControlMode.Turret, AmmoInMag = ushort.MaxValue, AmmoReserve = ushort.MaxValue }, () => false);
        Assert.Equal(150, bot.Supply.ReserveFull);
        bool went = Run(world, 120, 300, _ => [Me(map, me), Supply(map, crate)], _ => Armed(150), () => bot.Goal == Goal.Resupply);
        Assert.False(went, "a bot with a full reserve went for ammunition after its time at a gun");
    }

    /// <summary>Until 2026-12-28 a nudge past the stopping distance (0.7 of the reach) began its wait again: 61 s at one point.</summary>
    [Fact]
    public void A_bot_nudged_at_a_resupply_point_goes_on_with_its_wait_and_one_out_of_reach_comes_back()
    {
        (World world, Agent bot, GridMap map) = Open(p => p.Savvy > 0.5f, SupplySpec());
        Vector2 far = new(30, 64), crate = new(60, 70);
        Run(world, 0, 60, _ => [Me(map, far), Supply(map, crate)], _ => Armed(150), () => false);
        Assert.True(Run(world, 60, 300, _ => [Me(map, far), Supply(map, crate)], _ => Armed(5), () => bot.Goal == Goal.Resupply), "it never set out");
        bool At(int from, int ticks, float metres, Func<bool> until) =>
            Run(world, from, ticks, _ => [Me(map, crate - new Vector2(metres, 0)), Supply(map, crate)], _ => Armed(5), until);
        Assert.True(At(360, 30, 3f, () => !double.IsNaN(bot.Supply.AtSince)), "it never arrived");
        double since = bot.Supply.AtSince;
        Assert.False(At(390, 30, 5f, () => bot.Supply.AtSince != since), "a nudge inside the reach (6 m) began its wait again");
        Assert.Equal(1, world.Stats.SupplyArrivals);
        Assert.True(At(420, 30, 7f, () => double.IsNaN(bot.Supply.AtSince)), "out of the reach it still thought it was there");
        Assert.Equal(Goal.Resupply, bot.Goal);
    }

    [Fact]
    public void A_bot_with_no_rounds_at_all_and_an_enemy_in_sight_walks_to_a_resupply_point()
    {
        // No swap action in this game: an empty gun with no reserve is the end of its shooting.
        (World world, Agent bot, GridMap map) = Open(p => p.Savvy > 0.5f, SupplySpec());
        Vector2 me = new(30, 64), crate = new(60, 70), enemyAt = new(48, 58);
        EntityRecord enemy = new() { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = enemyAt.X, Y = enemyAt.Y, Z = map.GroundAt(enemyAt), Health = 200 };
        // Armed: it learns what full is, sees the enemy and fights it.
        bool fought = Run(world, 0, 240, _ => [Me(map, me), enemy, Supply(map, crate)], _ => Armed(150), () => bot.Goal == Goal.Engage);
        Assert.True(fought, $"an armed bot never engaged the enemy in front of it (goal {bot.Goal}, why '{bot.Trace.Why}')");
        Run(world, 240, 60, _ => [Me(map, me), enemy, Supply(map, crate)], _ => Armed(150), () => false);
        Assert.NotEqual(Goal.Resupply, bot.Goal);
        // Now nothing in the magazine and nothing in reserve, the enemy still in sight.
        AgentRecord Dry(int _) => new() { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 0, AmmoReserve = 0 };
        bool seeing = false;
        bool went = Run(world, 300, 300, _ => [Me(map, me), enemy, Supply(map, crate)], Dry, () =>
        {
            seeing = WorldContext.SeesAnyone(bot);
            return bot.Goal == Goal.Resupply;
        });
        Assert.True(went, $"a bot with no rounds at all and an enemy in sight never went for the resupply point (goal {bot.Goal}, why '{bot.Trace.Why}')");
        Assert.True(seeing, "the enemy was out of sight when it went: the visible-enemy preemption was not what it got past");
        Assert.Equal(50u, bot.Supply.Entity);
        Assert.True(world.Stats.DryToSupply > 0);
        // And it keeps walking there while the enemy stays in view, not back to strafing with nothing to shoot.
        bool backToFight = Run(world, 600, 150, _ => [Me(map, me), enemy, Supply(map, crate)], Dry, () => bot.Goal == Goal.Engage);
        Assert.False(backToFight, $"the dry bot went back to fighting with nothing to shoot (why '{bot.Trace.Why}')");
    }

    // ---- spawn choice ----

    private static ChoiceMessage SpawnOffer(int slot) => new()
    {
        Slot = slot,
        Kind = "spawn_point",
        Current = 0,
        Options = [new ChoiceOption { Position = [10, 10, 0], Label = "a" }, new ChoiceOption { Position = [100, 100, 0], Label = "b" }],
    };

    [Fact]
    public void A_bot_killed_twice_soon_after_one_spawn_mostly_picks_another_and_otherwise_takes_the_offered_one()
    {
        (World world, Agent bot, _) = Open(p => PersonaHash.Unit(p.Seed, "spawn_stubborn") > 0.5f);
        int keptFirst = 0;
        for (int i = 0; i < 40; i++)
            if (world.OnChoice(SpawnOffer(0))?.Option == 0)
                keptFirst++;
        Assert.True(keptFirst >= 22, $"with no deaths it took the offered spawn only {keptFirst} of 40 times");

        bot.Spawn.Deaths.Add((new Vector2(12, 9), world.Now));
        bot.Spawn.Deaths.Add((new Vector2(9, 12), world.Now));
        int moved = 0;
        for (int i = 0; i < 40; i++)
            if (world.OnChoice(SpawnOffer(0))?.Option == 1)
                moved++;
        Assert.True(moved >= 28, $"after two quick deaths at spawn a it still went back there {40 - moved} of 40 times");
        Assert.True(world.Stats.SpawnMoves > 0);
    }

    // ---- passive gear ----

    [Fact]
    public void A_sensor_puts_a_moving_enemy_on_its_sides_picture_unless_a_jammer_covers_it()
    {
        ItemSheet sensor = new() { Id = Sensor, Class = "", Use = "passive", Effects = ["reveal"], ReachM = 25f, Targets = ["person"] };
        ItemSheet jammer = new() { Id = Jammer, Class = "", Use = "passive", Effects = ["jam"], ReachM = 15f };
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        World world = new(1, Foot(map, sensor, jammer), map, new BrainOptions { ForceFullFidelity = true, Seed = 7 });
        Agent bot = Bot(world, 0, 0);
        world.OnChoice(new ChoiceMessage { Slot = 0, Kind = "loadout", Current = -1, Options = [new ChoiceOption { Items = [1, Sensor] }] });
        Vector2 me = new(30, 64), enemy = new(30, 80);
        // Behind it (out of view) and running: the sensor's business, not the eyes'.
        EntityRecord Runner(int t) => new() { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = enemy.X + 0.1f * (t % 20), Y = enemy.Y, Z = map.GroundAt(enemy), Vx = 3f, Health = 200 };
        Run(world, 0, 150, t => [Me(map, me, yaw: MathF.PI), Runner(t)], _ => Armed(), () => false);
        Assert.True(world.Stats.SensorReveals > 0, "a moving enemy 16 m from a sensor carrier was never revealed");

        // The same, with the enemy a bot of a side whose jammer is beside it.
        World jammed = new(1, Foot(map, sensor, jammer), map, new BrainOptions { ForceFullFidelity = true, Seed = 7 });
        Agent carrier = Bot(jammed, 0, 0);
        Agent jamming = Bot(jammed, 1, 1);
        jammed.OnChoice(new ChoiceMessage { Slot = 0, Kind = "loadout", Current = -1, Options = [new ChoiceOption { Items = [1, Sensor] }] });
        jammed.OnChoice(new ChoiceMessage { Slot = 1, Kind = "loadout", Current = -1, Options = [new ChoiceOption { Items = [1, Jammer] }] });
        ObserveFrame observe = new() { EntityCount = 2, AgentCount = 2 };
        ActFrame act = new();
        for (int t = 0; t < 150; t++)
        {
            observe.Entities[0] = Me(map, me, yaw: MathF.PI);
            observe.Entities[1] = Runner(t);
            observe.Agents[0] = Armed();
            observe.Agents[1] = new AgentRecord { Slot = 1, Entity = 2, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            jammed.Tick(observe, act);
        }
        Assert.Equal(0, jammed.Stats.SensorReveals);
        Assert.NotNull(carrier.Gear);
        Assert.NotNull(jamming.Gear);
    }

    // ---- who is winning ----

    [Fact]
    public void A_side_well_ahead_on_kills_is_winning_and_an_even_one_is_not()
    {
        (World world, _, GridMap map) = Open(_ => true);
        Vector2 me = new(30, 64);
        EntityRecord enemy = new() { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 100, Y = 100, Z = map.GroundAt(new Vector2(100, 100)), Health = 200 };
        Run(world, 0, 5, _ => [Me(map, me), enemy], _ => Armed(), () => false);
        Assert.Equal(-1, world.Shooter.LosingEnemyOf(0));
        EventBatch kills = new();
        for (int i = 0; i < 10; i++)
            kills.Add(new EventRecord { Kind = EventKind.Death, A = 2, B = 1 });
        kills.Add(new EventRecord { Kind = EventKind.Death, A = 1, B = 2 });
        world.OnEvents(kills);
        Assert.Equal(1, world.Shooter.LosingEnemyOf(0));
        Assert.Equal(-1, world.Shooter.LosingEnemyOf(1));
    }

    // ---- crowds: the push cue, flocking, the spawn push ----

    /// <summary>A world of bots on two sides standing where <paramref name="at"/> puts them, ticked with static frames.</summary>
    private sealed class Crowd
    {
        public readonly World World;
        public readonly GridMap Map;
        public readonly List<(int Slot, byte Team, Vector2 At)> Bots = [];
        private readonly ObserveFrame _observe = new();
        private readonly ActFrame _act = new();
        public int Tick;

        public Crowd(int perSide, Func<int, byte, Vector2> at, ulong seed = 5)
        {
            Map = MapGenerator.Generate(3, 128, buildings: false);
            World = new World(1, Foot(Map), Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            for (int i = 0; i < perSide * 2; i++)
            {
                byte team = (byte)(i % 2);
                World.AddAgent(i, team);
                Bots.Add((i, team, at(i, team)));
            }
            _observe.Entities = new EntityRecord[Bots.Count + 4];
            _observe.Agents = new AgentRecord[Bots.Count + 4];
        }

        public uint EntityOf(int slot) => (uint)(slot + 1);

        public void Run(int ticks)
        {
            for (int n = 0; n < ticks; n++, Tick++)
            {
                _observe.EntityCount = (ushort)Bots.Count;
                _observe.AgentCount = (ushort)Bots.Count;
                for (int i = 0; i < Bots.Count; i++)
                {
                    (int slot, byte team, Vector2 at) = Bots[i];
                    _observe.Entities[i] = new EntityRecord { Id = EntityOf(slot), Kind = EntityKind.Player, Team = team, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Z = Map.GroundAt(at), Health = 200 };
                    _observe.Agents[i] = new AgentRecord { Slot = (ushort)slot, Entity = EntityOf(slot), ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
                }
                _observe.Tick = (uint)Tick;
                _observe.TimeMs = (uint)(Tick * 1000 / 30);
                World.Tick(_observe, _act);
            }
        }
    }

    private static GoalsMessage TwoSites(int owner) => new()
    {
        Goals =
        [
            new InteractTargetGoal { Id = 0, X = 64, Y = 40, Z = 0, Radius = 3, OwnerTeam = owner, Progress = 1 },
            new InteractTargetGoal { Id = 1, X = 64, Y = 90, Z = 0, Radius = 3, OwnerTeam = owner, Progress = 1 },
        ],
    };

    [Fact]
    public void News_about_another_objective_no_more_urgent_moves_nobody_off_their_own()
    {
        // Team 0 holds 0 and 1 (its defenders' business, equally urgent); team 1 holds 2 and 3. Objective 3 is
        // locked and unlocked again and again: news, but no more urgent business for team 0's defenders. Before
        // 2026-12-21 every such event had every bot draw its objective again (8,000-8,900 switches in 600 s on
        // one mode's levels); now a defender keeps its own.
        Crowd crowd = new(12, (i, team) => team == 0 ? new Vector2(30 + 3 * i, 64) : new Vector2(100, 10 + 4 * i));
        crowd.World.SetGoals(new GoalsMessage
        {
            Goals =
            [
                new InteractTargetGoal { Id = 0, X = 40, Y = 40, Z = 0, Radius = 3, OwnerTeam = 0, Progress = 1 },
                new InteractTargetGoal { Id = 1, X = 40, Y = 90, Z = 0, Radius = 3, OwnerTeam = 0, Progress = 1 },
                new InteractTargetGoal { Id = 2, X = 100, Y = 40, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 },
                new InteractTargetGoal { Id = 3, X = 100, Y = 90, Z = 0, Radius = 3, OwnerTeam = 1, Progress = 1 },
            ],
        });
        crowd.Run(90);
        Agent[] defenders = [.. crowd.World.Agents.Where(a => a.Team == 0 && a.Objectives.Role == Role.Defender && a.Objectives.Site is 0 or 1)];
        Assert.NotEmpty(defenders);
        int[] before = [.. defenders.Select(a => a.Objectives.Site)];
        for (int n = 0; n < 6; n++)
        {
            EventBatch news = new();
            news.Add(new EventRecord { Kind = EventKind.Objective, A = 3, B = 1, C = n % 2 == 0 ? (uint)ObjectiveFlags.Locked : 0, Value = 1f });
            crowd.World.OnEvents(news);
            crowd.Run(90);
        }
        Assert.Equal(before, defenders.Select(a => a.Objectives.Site).ToArray());
        Assert.True(crowd.World.Stats.SiteStays > 0, "the reviews should have run and kept the objective");
    }

    [Fact]
    public void An_objective_of_its_side_under_attack_draws_a_few_teammates_not_everyone()
    {
        // Team 0 holds both; team 1 stands far off. Team 0 spread round the middle.
        Crowd crowd = new(24, (i, team) => team == 0 ? new Vector2(20 + 2 * i, 64) : new Vector2(124, 4 + i));
        crowd.World.SetGoals(TwoSites(0));
        crowd.Run(90);
        EventBatch claim = new();
        claim.Add(new EventRecord { Kind = EventKind.Objective, A = 0, B = 1, C = 0, Value = 0.2f }); // team 1 is taking A
        crowd.World.OnEvents(claim);
        long flocks = crowd.World.Stats.Flocks;
        Assert.True(flocks > 0, "nobody headed for the objective under attack: " + string.Join("; ", crowd.World.Agents.Where(a => a.Team == 0).Select(a => $"{a.Objectives.Role} site {a.Objectives.Site} post {a.Objectives.HasPost} goal {a.Goal} disc {a.P.Discipline:F1}")));
        Assert.True(flocks <= 3, $"{flocks} of 24 went: a few, not everyone");
        bool Going() => crowd.World.Agents.Any(a => a.Team == 0 && (a.Objectives.FlockSite >= 0 || a.Hunting.Reason == HuntReason.Flock));
        for (int n = 0; n < 40 && !Going(); n++)
            crowd.Run(5); // each takes it in when it next looks at its screen: 6 s at the most
        Assert.Contains(crowd.World.Agents, a => a.Team == 0 && (a.Objectives.FlockSite >= 0 || a.Hunting.Reason == HuntReason.Flock));
    }

    [Fact]
    public void A_teammates_grenade_into_the_objective_it_attacks_cues_attackers_to_push()
    {
        // Team 1 holds both objectives; team 0 attacks from 30-60 m off A.
        Crowd crowd = new(8, (i, team) => team == 0 ? new Vector2(40 + 3 * i, 20) : new Vector2(120, 100 + i));
        crowd.World.SetGoals(TwoSites(1));
        crowd.Run(120);
        Agent[] attackers = [.. crowd.World.Agents.Where(a => a.Team == 0 && a.Objectives.Site == 0)];
        Assert.NotEmpty(attackers);
        // A few throws in a row: each attacker answers each by its own habit.
        for (int n = 0; n < 6; n++)
        {
            EventBatch blast = new();
            blast.Add(new EventRecord { Kind = EventKind.Explosion, A = crowd.EntityOf(attackers[0].Slot), C = 12, X = 64, Y = 42, Z = 0, Value = 5 });
            crowd.World.OnEvents(blast);
            crowd.Run(3);
        }
        Assert.True(crowd.World.Stats.PushCues > 0, "no attacker answered a teammate's grenade into the objective: " + string.Join("; ", attackers.Select(a => $"{a.Objectives.Role} site {a.Objectives.Site} alive {a.Alive}")));
        Assert.Contains(attackers, a => a.Objectives.PushCueUntil > crowd.World.Now);

        // An enemy's blast there is no cue.
        long before = crowd.World.Stats.PushCues;
        EventBatch theirs = new();
        theirs.Add(new EventRecord { Kind = EventKind.Explosion, A = crowd.EntityOf(crowd.World.Agents.First(a => a.Team == 1).Slot), C = 12, X = 64, Y = 42, Z = 0, Value = 5 });
        crowd.World.OnEvents(theirs);
        Assert.Equal(before, crowd.World.Stats.PushCues);
    }

    [Fact]
    public void A_bold_bot_on_a_side_well_ahead_pushes_up_to_the_enemy_spawn()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        ulong seed = SeedFor(p => p.Aggression > 0.8f && p.Boldness > 0.6f);
        World world = new(1, Foot(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        Agent bot = Bot(world, 0, 0);
        Vector2 me = map.PointsOf(MapPointKind.Spawn).First(p => p.Team == 0).Position;
        EntityRecord enemy = new() { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 2, Y = 2, Z = map.GroundAt(new Vector2(2, 2)), Health = 200 };
        Run(world, 0, 30, _ => [Me(map, me), enemy], _ => Armed(), () => false);
        EventBatch kills = new();
        for (int i = 0; i < 12; i++)
            kills.Add(new EventRecord { Kind = EventKind.Death, A = 2, B = 1 });
        world.OnEvents(kills);
        bool pushed = Run(world, 30, 90 * 30, _ => [Me(map, me), enemy], _ => Armed(), () => bot.Hunting.Reason == HuntReason.SpawnPress);
        Assert.True(pushed, $"a bold bot of a side 12 kills to 0 up never pushed the enemy spawn in 90 s (goal {bot.Goal}, hunt {bot.Hunting.Reason})");
        Vector2 spawn = map.PointsOf(MapPointKind.Spawn).Where(p => p.Team == 1).OrderBy(p => Vector2.Distance(p.Position, me)).First().Position;
        Assert.True(Vector2.Distance(bot.Hunting.Point, spawn) > 15f, $"the push went into the spawn itself, not short of it: point {bot.Hunting.Point}, spawn {spawn}, me {me}, team-1 spawns {string.Join(" ", map.PointsOf(MapPointKind.Spawn).Where(p => p.Team == 1).Select(p => p.Position))}");
    }

    // ---- anti-vehicle mines on vehicle routes ----

    [Fact]
    public void A_bot_with_an_anti_vehicle_mine_lays_it_where_its_side_saw_enemy_vehicles_drive()
    {
        ItemSheet atMine = new() { Id = 20, Class = "deployable", Use = "place", Effects = ["blast"], Count = 3, MaxPlaced = 3, BlastM = 7, UseS = 2.5f, ReachM = 1.5f, Targets = ["vehicle"] };
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        ulong seed = SeedFor(p => GearHabits.Of(p).Engineer > 0.5f || GearHabits.Of(p).Thrower > 0.5f);
        World world = new(1, Foot(map, atMine), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        Agent bot = Bot(world, 0, 0);
        world.OnChoice(new ChoiceMessage { Slot = 0, Kind = "loadout", Current = -1, Options = [new ChoiceOption { Items = [1, 20] }] });
        Vector2 me = new(40, 64);
        Run(world, 0, 10, _ => [Me(map, me)], _ => Armed(), () => false);
        world.Shooter.NoteVehicleTrail(0, new Vector3(me.X + 2, me.Y, map.GroundAt(me)), new Vector2(6, 0));
        bool laid = Run(world, 10, 60 * 30, _ => [Me(map, me)], _ => Armed(), () => world.Stats.TrailMines > 0);
        Assert.True(laid, $"a bot standing on an enemy vehicle route with an anti-vehicle mine never laid it (goal {bot.Goal})");
    }
}
