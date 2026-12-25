using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The four individuality layers: tonight's session,
/// this match's agenda and the late collapse, the hands on the pad, and the
/// split-second tells. Worlds are driven frame by frame as HabitsTests does.
/// </summary>
public sealed class IndividualityTests
{
    private static Manifest Foot(GridMap map, bool vehicles = false)
    {
        Manifest manifest = new()
        {
            Title = "test",
            Build = "1",
            TickHz = 30,
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            GoalKinds = [GoalKinds.InteractTarget],
            KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit()],
        };
        manifest.SetControl(new ControlContract
        {
            ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
            Actions = ["fire", "sprint", "reload", "interact", "use_item"],
            Look = new LookSpec(),
            Move = new MoveSpec(),
        });
        if (vehicles)
            manifest.Vehicles.Add(new VehicleSpec { Id = 0, Class = "wheeled", Seats = [new SeatSpec { Role = "passenger", Mode = "ride" }] });
        return manifest;
    }

    private static EntityRecord Body(GridMap map, uint id, byte team, Vector2 at, float yaw = 0, bool alive = true, Vector2 velocity = default) =>
        new()
        {
            Id = id, Kind = EntityKind.Player, Team = team, Flags = alive ? EntityFlags.Alive : 0,
            X = at.X, Y = at.Y, Z = map.GroundAt(at), Yaw = yaw, Health = 200, Vx = velocity.X, Vy = velocity.Y,
        };

    private static AgentRecord Armed() => new() { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };

    /// <summary>Runs ticks with the given entities; stops early when <paramref name="until"/> holds.</summary>
    private static bool Run(World world, int fromTick, int ticks, Func<int, EntityRecord[]> entities, Func<bool>? until = null, Action<int>? each = null)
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
            observe.Agents[0] = Armed();
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 1000 / 30);
            world.Tick(observe, act);
            each?.Invoke(t);
            if (until?.Invoke() == true)
                return true;
        }
        return false;
    }

    // ---- Layer 2: the night ----

    [Fact]
    public void Nights_drift_from_steady_toward_tired_over_many_matches_and_carry_across_them()
    {
        DateTime clock = new(2010, 3, 5, 20, 0, 0, DateTimeKind.Utc);
        SessionTuning t = new();
        List<string> Run10(out List<SessionRecord> nights)
        {
            DateTime local = clock;
            SessionDirector director = new(() => local);
            nights = [];
            List<(string, Persona)> seated = [];
            for (int i = 0; i < 40; i++)
            {
                Persona p = Persona.Generate(1000UL + (ulong)i);
                SessionRecord r = director.Join($"acct{i}", p, 7, t);
                r.Condition = SessionCondition.Steady; // every night starts ordinary here
                nights.Add(r);
                seated.Add(($"acct{i}", p));
            }
            List<string> trace = [];
            for (int m = 0; m < 10; m++)
            {
                local = local.AddMinutes(t.MatchMinutes);
                director.EndMatch(seated, t);
                trace.Add(string.Join(",", nights.Select(n => n.Condition)));
            }
            // The same accounts within the idle timeout carry on their night.
            SessionRecord again = director.Join("acct0", Persona.Generate(1000UL), 7, t);
            Assert.Same(nights[0], again);
            Assert.Equal(10, again.MatchesPlayed);
            // Gone longer than the timeout: a new night.
            local = local.AddMinutes(t.IdleTimeoutMin + 5);
            SessionRecord fresh = director.Join("acct0", Persona.Generate(1000UL), 7, t);
            Assert.NotSame(nights[0], fresh);
            Assert.Equal(0, fresh.MatchesPlayed);
            // Logged off: forgotten at once.
            director.LoggedOff("acct1");
            Assert.Null(director.Find("acct1"));
            return trace;
        }
        List<string> first = Run10(out List<SessionRecord> a);
        List<string> second = Run10(out _);
        Assert.Equal(first, second); // deterministic for the same night
        int tired = a.Count(n => n.Condition == SessionCondition.Tired);
        Assert.True(tired >= 32, $"only {tired} of 40 were tired after 10 matches");
        // Nobody is tired before the onset (the first matches of a night that started fresh).
        int earlyTired = first[0].Split(',').Count(c => c == nameof(SessionCondition.Tired));
        Assert.True(earlyTired <= 12, $"{earlyTired} of 40 tired after one match");
    }

    /// <summary>
    /// 2026-12-22: the stuck check does not run while a bot stands on purpose (behind cover, at a post). Its first step
    /// after that is not a stuck, though it is still where it was; pushing on and getting nowhere is.
    /// </summary>
    [Fact]
    public void A_first_step_after_standing_still_is_no_stuck()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        World world = new(1, Foot(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 11 });
        world.AddAgent(0, 0);
        Agent bot = world.Agents[0];
        Vector2 at = new(40, 64), east = Vector2.UnitX;
        Run(world, 0, 5, _ => [Body(map, 1, 0, at)]);
        long stuck = world.Stats.StuckEvents;
        double now = world.Now;
        (bot.Nav.StuckReference, bot.Nav.StuckCheckAt, bot.Nav.StuckSeenAt, bot.Nav.SidestepUntil) = (at, now - 2, now - 3, 0);
        Vector2 way = east;
        world.Shooter.CheckStuck(bot, at, ref way);
        Assert.Equal(stuck, world.Stats.StuckEvents);
        Assert.Equal(east, way); // no sidestep
        (bot.Nav.StuckCheckAt, bot.Nav.StuckSeenAt) = (now - 0.01, now - 0.03);
        world.Shooter.CheckStuck(bot, at, ref way);
        Assert.Equal(stuck + 1, world.Stats.StuckEvents);
        Assert.NotEqual(east, way);
    }

    [Fact]
    public void A_distracted_pause_stands_still_without_stuck_recovery_and_breaks_under_fire()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        World world = new(1, Foot(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 14 });
        world.AddAgent(0, 0);
        Agent bot = world.Agents[0];
        bot.Tonight.Session = SessionCondition.Distracted;
        bot.Tonight.NextDistractedAt = 0;
        Vector2 at = new(40, 64);
        bool paused = Run(world, 0, 30 * 20, _ => [Body(map, 1, 0, at)], () => bot.Tonight.DistractedUntil > world.Now);
        Assert.True(paused, $"no distracted pause in 20 s (goal {bot.Goal})");
        Assert.Equal("distracted pause", bot.Tonight.Note);
        double length = bot.Tonight.DistractedUntil - world.Now;
        Assert.InRange(length, 3.9, 12.1);
        long stuck = world.Stats.StuckEvents;
        int tick = (int)(world.Now * 30) + 1;
        Run(world, tick, 60, _ => [Body(map, 1, 0, at)]);
        Assert.Equal(stuck, world.Stats.StuckEvents); // standing distracted is not being stuck
        Assert.Equal(MoveSource.Distracted, bot.Trace.LastMoveSource);
        Assert.Equal(default, bot.Intent.Move);
        // Shot at: it snaps back at once.
        bot.Combat.LastAttackedAt = world.Now;
        Run(world, tick + 60, 2, _ => [Body(map, 1, 0, at)]);
        Assert.Equal(0.0, bot.Tonight.DistractedUntil);
        Assert.Null(bot.Tonight.Note);
        Assert.True(world.Stats.DistractedPauses >= 1);
    }

    // ---- Layer 3: agendas ----

    [Fact]
    public void Agendas_span_every_kind_across_a_64_bot_lobby()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        World world = new(1, Foot(map, vehicles: true), map, new BrainOptions { Seed = 4 });
        for (int i = 0; i < 64; i++)
            world.AddAgent(i, i % 2);
        Dictionary<MatchAgenda, int> counts = world.Agents.GroupBy(a => a.Wants.Agenda).ToDictionary(g => g.Key, g => g.Count());
        foreach (MatchAgenda agenda in Enum.GetValues<MatchAgenda>())
            Assert.True(counts.GetValueOrDefault(agenda) > 0, $"no {agenda} in 64 bots: {string.Join(", ", counts)}");
        Assert.True(counts[MatchAgenda.PlayToWin] < 40, "play-to-win swamps the lobby");
        // Sessions and hands vary too.
        Assert.True(world.Agents.Select(a => a.Tonight.Session).Distinct().Count() >= 4);
        Assert.Equal(4, world.Agents.Select(a => a.Tonight.Hand).Distinct().Count());
        Assert.InRange(world.Agents.Average(a => a.Tonight.Familiarity), 0.2, 0.8);
    }

    [Fact]
    public void Party_mates_mostly_share_their_night_and_strangers_do_not()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        int pairs = 0, same = 0, strangerPairs = 0, strangerSame = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            World world = new(1, Foot(map), map, new BrainOptions { Seed = seed });
            for (int i = 0; i < 64; i++)
                world.AddAgent(i, i % 2);
            List<Agent> list = [.. world.Agents];
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    if (list[i].Team != list[j].Team)
                        continue;
                    bool party = list[i].Social.Party >= 0 && list[i].Social.Party == list[j].Social.Party;
                    bool match = list[i].Tonight.Session == list[j].Tonight.Session;
                    if (party) { pairs++; if (match) same++; }
                    else { strangerPairs++; if (match) strangerSame++; }
                }
        }
        Assert.True(pairs >= 20, $"only {pairs} party pairs");
        float shared = same / (float)pairs, chance = strangerSame / (float)strangerPairs;
        Assert.True(shared >= 0.5f && shared > chance + 0.25f, $"party mates share the night {shared:P0}, strangers {chance:P0}");
    }

    [Fact]
    public void Agendas_shift_what_a_bot_goes_for()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        World world = new(1, Foot(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 4 });
        world.AddAgent(0, 0);
        Agent a = world.Agents[0];
        a.Tonight.Session = SessionCondition.Steady;
        a.Wants.Collapse = CollapseResponse.None;
        a.Tonight.Familiarity = 0.5f;
        AgentBias Bias(MatchAgenda agenda, int grudgeLives = 0)
        {
            a.Wants.Agenda = agenda;
            a.Wants.GrudgeLivesLeft = grudgeLives;
            AgentBias b = DecisionEngine.ComputeBias(a, world.Tuning, 1f);
            world.Mind.ApplyIndividualityBias(a, ref b);
            return b;
        }
        AgentBias win = Bias(MatchAgenda.PlayToWin);
        AgentBias grudge = Bias(MatchAgenda.GrudgeHunter, 3);
        AgentBias newbie = Bias(MatchAgenda.LostNewbie);
        AgentBias duelist = Bias(MatchAgenda.BacklineDuelist);
        AgentBias padder = Bias(MatchAgenda.StatProtector);
        Assert.True(grudge.HuntMult > 1.5f * win.HuntMult, "the grudge hunter does not hunt harder");
        Assert.True(newbie.HuntMult < win.HuntMult && newbie.CampMult < win.CampMult, "the lost newbie still hunts and camps like anyone");
        Assert.True(duelist.CampMult > 1.5f * win.CampMult && duelist.ChaseMult < win.ChaseMult, "the duelist does not hold its lane");
        Assert.True(padder.ObjectiveMult < win.ObjectiveMult);
        a.Wants.Agenda = MatchAgenda.BacklineDuelist;
        Assert.True(world.Mind.IndivPushMult(a) < 1f, "the duelist closes in like anyone (holds range)");

        // The lost newbie leans its walk toward a teammate ahead of it.
        Vector2 me = new(40, 64), mate = new(55, 72);
        Run(world, 0, 2, _ => [Body(map, 1, 0, me), Body(map, 2, 0, mate)]);
        a.Wants.Agenda = MatchAgenda.LostNewbie;
        a.Goal = Goal.Roam;
        a.Intent.Move = new Vector2(1, 0);
        a.Intent.Speed = 1;
        EntityRecord body = Body(map, 1, 0, me);
        world.Mind.IndividualityButtons(a, ref body, me);
        Assert.True(a.Intent.Move.Y > 0.1f, $"the newbie walked straight on ({a.Intent.Move}) instead of toward the teammate");
        a.Wants.Agenda = MatchAgenda.PlayToWin;
        a.Intent.Move = new Vector2(1, 0);
        world.Mind.IndividualityButtons(a, ref body, me);
        Assert.Equal(new Vector2(1, 0), a.Intent.Move); // a player who knows the map keeps its line
    }

    [Fact]
    public void A_grudge_hunter_killed_from_behind_hunts_that_killer_for_several_lives()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        World world = new(1, Foot(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 12 });
        world.AddAgent(0, 0);
        Agent bot = world.Agents[0];
        bot.Wants.Agenda = MatchAgenda.GrudgeHunter;
        Vector2 me = new(60, 64), killer = new(30, 64); // behind it: it faces east
        Run(world, 0, 60, _ => [Body(map, 1, 0, me)]);
        bot.Combat.LastAttacker = 2;
        bot.Combat.LastAttackedAt = world.Now;
        Run(world, 60, 1, _ => [Body(map, 1, 0, me, alive: false), Body(map, 2, 1, killer, yaw: 0)]);
        Assert.InRange(bot.Wants.GrudgeLivesLeft, 3, 5);
        Assert.Equal(2u, bot.Wants.GrudgeEntity);
        Assert.True(bot.Social.RevengePending);
        int lives = bot.Wants.GrudgeLivesLeft;
        bool hunting = Run(world, 61, 30 * 6, t => [Body(map, 1, 0, me, alive: t >= 90), Body(map, 2, 1, killer, yaw: 0)],
            () => bot.Hunting.Reason == HuntReason.Revenge);
        Assert.True(hunting, $"no revenge hunt after the respawn (goal {bot.Goal}, hunt {bot.Hunting.Reason})");
        Assert.Equal(lives - 1, bot.Wants.GrudgeLivesLeft);
        Assert.Equal("grudge: hunting its killer", bot.Wants.Note);
    }

    [Fact]
    public void A_late_collapse_splits_a_losing_side_by_who_they_are()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        TuningProfile tuning = new();
        tuning.Individuality.Agenda.CollapseAfterS = 0;
        World world = new(1, Foot(map), map, new BrainOptions { Seed = 5, Tuning = tuning });
        for (int i = 0; i < 16; i++)
            world.AddAgent(i, i % 2);
        // Three of the losing side, made to be a ratio protector, a locked-in
        // player out to win, and one just vibing (none a stat-padder by cast,
        // and the would-be pusher not a wildcard or a menace by nature).
        List<Agent> team0 = world.Agents.Where(a => a.Team == 0 && a.P.Cast != CastKind.StatPadder).ToList();
        Agent pusher = team0.First(a => a.P.Archetype is not (PlayArchetype.Wildcard or PlayArchetype.Menace));
        List<Agent> losers = [team0.First(a => a != pusher), pusher, team0.Last(a => a != pusher)];
        Assert.Equal(3, losers.Distinct().Count());
        losers[0].Wants.Agenda = MatchAgenda.StatProtector;
        losers[1].Wants.Agenda = MatchAgenda.PlayToWin;
        losers[1].Tonight.Session = SessionCondition.LockedIn;
        losers[2].Wants.Agenda = MatchAgenda.JustVibing;
        EventBatch events = new();
        events.Add(new EventRecord { Kind = EventKind.Score, A = 0, Value = 100 });
        events.Add(new EventRecord { Kind = EventKind.Score, A = 1, Value = 300 });
        world.OnEvents(events);
        world.Mind.UpdateScoreboard();
        Assert.True(world.Shooter.TeamCollapsing(0));
        Assert.False(world.Shooter.TeamCollapsing(1));
        Assert.Equal(CollapseResponse.PullBack, losers[0].Wants.Collapse);
        Assert.Equal(CollapseResponse.DesperatePush, losers[1].Wants.Collapse);
        Assert.Equal(CollapseResponse.Chaos, losers[2].Wants.Collapse);
        Assert.All(world.Agents.Where(a => a.Team == 1), a => Assert.Equal(CollapseResponse.None, a.Wants.Collapse));
        Assert.StartsWith("late-match collapse", losers[0].Wants.Note);
        // The scores level: the collapse is over.
        events.Count = 0;
        events.Add(new EventRecord { Kind = EventKind.Score, A = 0, Value = 300 });
        world.OnEvents(events);
        world.Mind.UpdateScoreboard();
        Assert.All(world.Agents, a => Assert.Equal(CollapseResponse.None, a.Wants.Collapse));
    }

    // ---- Layer 1: hands ----

    /// <summary>One 90° turn onto a target with the given hand; the yaw trace and the stick.</summary>
    private static (float Overshoot, float PeakRate, float SettleS, float MeanLateError, float WeaveX) Turn(AimHandStyle hand, ulong seed, float noise = 1f)
    {
        Persona p = Persona.Generate(seed);
        Agent a = new(0, 0, p) { Tonight = { Hand = hand }, Goal = Goal.Engage, Motor = { AimNoiseMult = noise } };
        HumanMotor motor = new() { Hands = new HandsTuning() };
        LookSpec spec = new();
        LookTuning tune = LookTuning.Of(spec);
        ActionBits bits = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        ActRecord act = default;
        EntityRecord me = new() { Id = 1, Kind = EntityKind.Player, Flags = EntityFlags.Alive, X = 0, Y = 0, Z = 0, Yaw = 0 };
        const float dt = 1f / 30f, target = MathF.PI / 2;
        float overshoot = 0, peak = 0, settle = float.NaN, late = 0;
        int lateN = 0;
        for (int t = 0; t < 90; t++)
        {
            a.Intent = default;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = new Vector3(0, 20, BodyHeights.Usual.Eye);
            a.Intent.Move = new Vector2(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw)); // walking the way it faces
            a.Intent.Speed = 1;
            motor.Step(a, ref me, dt, t * dt, (uint)t, ref act, tune, bits);
            float s = act.Axis2 / 32767f;
            float mag = MathF.Abs(s);
            float rate = mag <= tune.Deadzone ? 0 : -MathF.Sign(s) * tune.MaxTurn * MathF.Pow((mag - tune.Deadzone) / (1 - tune.Deadzone), spec.CurveExponent);
            peak = MathF.Max(peak, MathF.Abs(rate));
            me.Yaw += rate * dt;
            float error = target - me.Yaw;
            overshoot = MathF.Max(overshoot, -error);
            if (float.IsNaN(settle) && MathF.Abs(error) < 0.02f)
                settle = t * dt;
            if (t >= 45)
            {
                late += MathF.Abs(error);
                lateN++;
            }
        }
        return (overshoot, peak, float.IsNaN(settle) ? 99 : settle, late / lateN, a.Motor.MoveStick.X);
    }

    [Fact]
    public void Hand_styles_give_distinct_stick_profiles_inside_the_top_turn_rate()
    {
        float top = new LookSpec().MaxTurnDegS * MathF.PI / 180f;
        float measuredOver = 0, flickOver = 0, measuredPeak = 0, flickPeak = 0, measuredLate = 0, panicLate = 0, measuredSettle = 0, leftSettle = 0;
        int weaves = 0;
        const int N = 24;
        for (ulong s = 1; s <= N; s++)
        {
            var m = Turn(AimHandStyle.MeasuredTracker, s);
            var f = Turn(AimHandStyle.HighSensOverflicker, s);
            var l = Turn(AimHandStyle.LeftStickAimer, s);
            var pz = Turn(AimHandStyle.PanicSprayer, s, noise: new HandsTuning().PanicAimNoiseMult);
            foreach (var r in new[] { m, f, l, pz })
                Assert.True(r.PeakRate <= top + 1e-3f, $"turned {r.PeakRate} rad/s past the game's top {top}");
            Assert.True(MathF.Abs(m.WeaveX) < 0.05f, "a measured tracker weaves");
            if (MathF.Abs(l.WeaveX) > 0.1f)
                weaves++;
            measuredOver += m.Overshoot; flickOver += f.Overshoot;
            measuredPeak += m.PeakRate; flickPeak += f.PeakRate;
            measuredLate += m.MeanLateError; panicLate += pz.MeanLateError;
            measuredSettle += m.SettleS; leftSettle += l.SettleS;
        }
        Assert.True(flickOver > measuredOver * 1.2f + 0.01f, $"overflickers overshoot {flickOver / N:F3} rad vs measured {measuredOver / N:F3}");
        Assert.True(flickPeak > measuredPeak, $"overflickers whip {flickPeak / N:F2} rad/s vs {measuredPeak / N:F2}");
        Assert.True(weaves >= N / 2, $"only {weaves} of {N} left-stick aimers strafed onto the target");
        Assert.True(leftSettle > measuredSettle, $"left-stick aimers settle at {leftSettle / N:F2} s vs {measuredSettle / N:F2} s with a softer right stick");
        Assert.True(panicLate > measuredLate, $"a panicking sprayer's aim is no looser ({panicLate / N:F4} vs {measuredLate / N:F4})");
    }

    // ---- Layer 4: the startle ----

    [Fact]
    public void A_teammate_bursting_round_a_corner_startles_briefly_and_never_draws_fire()
    {
        // An open arena with a building to the bot's front-left: its south face at y = 33.
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        for (int y = 33; y < 50; y++)
            for (int x = 24; x < 27; x++)
                blocked[y * 64 + x] = 1;
        GridMap map = new("startle", 64, 64, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(12, 32), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(52, 32), 2),
        ]);
        TuningProfile tuning = new();
        tuning.Individuality.Tells.StartleChance = 1f;
        World world = new(1, Foot(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 9, Tuning = tuning });
        world.AddAgent(0, 0);
        Agent bot = world.Agents[0];
        bot.Tonight.Session = SessionCondition.Tired; // and no distracted pause in the way
        bot.Tonight.NextDistractedAt = double.PositiveInfinity;
        Vector2 me = new(20, 31.5f);
        // Behind the building for two seconds (out of sight), then round its corner, close and fast.
        Vector2 hidden = new(29, 42), burst = new(24.5f, 32f);
        int startleTicks = 0;
        bool fired = false;
        EntityRecord[] Frame(int t) => t < 60
            ? [Body(map, 1, 0, me), Body(map, 2, 0, hidden)]
            : [Body(map, 1, 0, me), Body(map, 2, 0, burst, velocity: new Vector2(-6, -0.5f))];
        Run(world, 0, 60 + 90, Frame, null, t =>
        {
            if (bot.Trace.LastGazeSource == GazeSource.Startle)
                startleTicks++;
            fired |= bot.Intent.Fire;
        });
        Assert.Equal(1, world.Stats.Startles);
        Assert.InRange(startleTicks, 3, 9); // 150–240 ms at 30 Hz, give or take a tick
        Assert.False(fired, "a startled bot pulled the trigger on a teammate");
        Assert.Equal(2u, bot.Tells.StartleEntity);
    }

    [Fact]
    public void A_teammate_walking_up_in_plain_view_does_not_startle()
    {
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        GridMap map = new("open", 64, 64, 1f, blocked, [new(MapPointKind.Spawn, 0, 0, new Vector2(12, 32), 2)]);
        TuningProfile tuning = new();
        tuning.Individuality.Tells.StartleChance = 1f;
        World world = new(1, Foot(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 9, Tuning = tuning });
        world.AddAgent(0, 0);
        world.Agents[0].Tonight.NextDistractedAt = double.PositiveInfinity;
        Vector2 me = new(20, 32);
        // Straight at it from 15 m ahead at a run: seen all the way.
        Run(world, 0, 90, t => [Body(map, 1, 0, me), Body(map, 2, 0, new Vector2(35 - t * 0.2f, 32), velocity: new Vector2(-6, 0))]);
        Assert.Equal(0, world.Stats.Startles);
    }
}
