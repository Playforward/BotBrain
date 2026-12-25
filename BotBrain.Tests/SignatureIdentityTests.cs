using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>
/// The same moment, other people, other acts (V2-E): two kinds of player are put in exactly the same place with the same thing
/// happening to them, and most of the time they must do something different.
/// </summary>
public sealed class SignatureIdentityTests
{
    private const int Hz = 30, People = 300;
    private const float Diverge = 0.70f;
    private const uint Reload = 1u << 2;

    /// <summary>160 m of open ground with one wall to get behind, beside the spot the bot stands on.</summary>
    private static GridMap Field()
    {
        const int w = 160;
        byte[] blocked = new byte[w * w];
        for (int i = 0; i < w; i++)
            blocked[i] = blocked[(w - 1) * w + i] = blocked[i * w] = blocked[i * w + w - 1] = 1;
        for (int y = 83; y < 90; y++)
            blocked[y * w + 63] = blocked[y * w + 64] = 1;
        return new GridMap("same-moment", w, w, 1f, blocked,
            [new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(20, 80), 3f, 0f), new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(140, 80), 3f, MathF.PI)]);
    }

    private static readonly GridMap Map = Field();

    private static Manifest Game() => new()
    {
        Title = "same-moment", Build = "1", TickHz = Hz, LookOutput = "stick",
        Space = new SpaceSpec { Map = new MapRef { Id = Map.Id, Hash = Map.Hash() } },
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        GoalKinds = [GoalKinds.InteractTarget],
        KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit()],
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "crouch", "prone", "aim", "interact"],
                Look = new LookSpec(), Move = new MoveSpec { WalkMS = 4.2f, SprintMS = 6.5f, CrouchMS = 2f },
            },
        ],
    };

    /// <summary>A stage: bodies stay where they are put, whatever the sticks say, so that only the decision differs.</summary>
    private sealed class Stage
    {
        public readonly World World;
        public readonly List<EntityRecord> Bodies = [];
        public readonly ActFrame Act = new();
        public int Ammo = 30;
        private readonly ObserveFrame _seen = new();
        private readonly int _bots;
        private uint _tick;

        public Stage(ulong seed, int bots = 1, Action<IndividualityTuning>? tune = null)
        {
            TuningProfile tuning = new();
            tune?.Invoke(tuning.Individuality);
            World = new World(1, Game(), Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
            for (int i = 0; i < bots; i++)
            {
                World.AddAgent(i, 0);
                Body((uint)i + 1, 0, new Vector2(60, 80 + 2 * i), 0);
            }
            _bots = bots;
        }

        public Agent Bot => World.Agents[0];

        public void Body(uint id, byte team, Vector2 at, float yaw, Vector2 going = default) => Bodies.Add(new EntityRecord
        {
            Id = id, Kind = EntityKind.Player, Team = team, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Yaw = yaw, Health = 254, HeldItem = 1, Vx = going.X, Vy = going.Y,
        });

        public void Set(uint id, Func<EntityRecord, EntityRecord> change)
        {
            int i = Bodies.FindIndex(b => b.Id == id);
            Bodies[i] = change(Bodies[i]);
        }

        public void Hit(uint victim, uint by, Vector2 from)
        {
            EventBatch hit = new();
            hit.Add(new EventRecord { Kind = EventKind.Damage, A = victim, B = by, X = from.X, Y = from.Y, Value = 25 });
            World.OnEvents(hit);
        }

        public void Play(float seconds, Func<bool>? until = null)
        {
            for (int n = 0; n < seconds * Hz; n++)
            {
                _tick++;
                (_seen.Tick, _seen.TimeMs, _seen.EntityCount, _seen.AgentCount) = (_tick, _tick * 1000 / Hz, (ushort)Bodies.Count, (ushort)_bots);
                for (int i = 0; i < Bodies.Count; i++)
                    _seen.Entities[i] = Bodies[i];
                for (int i = 0; i < _bots; i++)
                    _seen.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)i + 1, ControlMode = ControlMode.FootShooter, AmmoInMag = (ushort)Ammo, AmmoReserve = 150 };
                (Act.Count, Act.CommandCount) = (0, 0);
                World.Tick(_seen, Act);
                if (until?.Invoke() == true)
                    return;
            }
        }
    }

    /// <summary>What people of one kind do, one act each.</summary>
    private static string[] Acts(Func<PlayerProfile, bool> kind, Func<ulong, string?> act)
    {
        List<string> acts = [];
        for (ulong seed = 1; acts.Count < People && seed < 8000; seed++)
        {
            Persona p = Persona.Generate(seed * 1000003UL + 17);
            if (kind(p.Profile!) && act(seed) is { } what)
                acts.Add(what);
        }
        Assert.Equal(People, acts.Count);
        return [.. acts];
    }

    /// <summary>Of all pairs of one from each side, the share that did something different.</summary>
    private static void AssertDiverge(string[] one, string[] other)
    {
        float different = one.Sum(x => other.Count(y => x != y)) / (float)(one.Length * other.Length);
        static string Say(string[] acts) => string.Join(", ", acts.GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"));
        Assert.True(different >= Diverge, $"{different:P0} of the pairs differ; one kind: {Say(one)}; the other: {Say(other)}");
    }

    private static readonly Vector2 Far = new(88, 80);

    /// <summary>Hit once in an even duel at 28 m, with a wall three metres away.</summary>
    private static string? InADuel(ulong seed)
    {
        Stage s = new(seed);
        s.Body(9, 1, Far, MathF.PI);
        s.Play(4, () => s.Bot.Goal == Goal.Engage);
        if (s.Bot.Goal != Goal.Engage)
            return null;
        s.Set(1, b => b with { Health = 200 });
        s.Hit(1, 9, Vector2.UnitX);
        bool left = false;
        s.Play(1, () => left = s.Bot.Goal == Goal.Cover || s.World.Now < s.Bot.Ways.BackUntil);
        return left ? "got out of it" : "fought on";
    }

    [Fact]
    public void Hit_in_a_duel_the_proud_fight_on_and_the_pragmatic_get_out_of_it() =>
        AssertDiverge(Acts(p => p.Duel == DuelMentality.EgoDuelist, InADuel), Acts(p => p.Duel == DuelMentality.Pragmatist, InADuel));

    /// <summary>A blind corner two metres on, a friend beside it going the same way.</summary>
    private static string? AtADoorway(ulong seed)
    {
        Stage two = new(seed, bots: 2);
        two.Set(2, b => b with { X = 58, Y = 80, Vx = 4 });
        two.Play(1);
        Agent a = two.Bot;
        a.Goal = Goal.Objective;
        a.Spawn.ReadyUntil = 0; // on its way, not waiting about at its spawn
        a.Nav.CornerAt = new Vector2(62, 80);
        bool stood = two.World.Shooter.AtTheCorner(a, new Vector2(60, 80), blind: true, hurried: false, out bool runs);
        double wait = a.Ways.CornerUntil - two.World.Now;
        if (stood)
            Assert.InRange(wait, 0.5, 2.2);
        return runs ? "went first" : stood && wait >= 1 ? "let the friend go first" : "slowed for it";
    }

    [Fact]
    public void At_a_doorway_an_entry_fragger_goes_first_and_a_baiter_lets_a_friend() =>
        AssertDiverge(Acts(p => p.Tempo == PushTempo.EntryFragger, AtADoorway), Acts(p => p.Tempo == PushTempo.Baiter, AtADoorway));

    /// <summary>Shooting at one at 28 m when another steps out at 15.</summary>
    private static string? WithTwoInSight(ulong seed)
    {
        Stage s = new(seed);
        s.Body(9, 1, Far, MathF.PI);
        s.Play(4, () => s.Bot.Goal == Goal.Engage);
        if (s.Bot.TargetEntity != 9)
            return null;
        s.Body(10, 1, new Vector2(74.7f, 76), MathF.PI);
        s.Play(2.5f, () => s.Bot.TargetEntity == 10 || s.Bot.Goal == Goal.Cover);
        return s.Bot.TargetEntity == 10 ? "took the nearer one" : s.Bot.Goal == Goal.Cover ? "got out: two against one" : "stayed on the first";
    }

    [Fact]
    public void With_a_second_enemy_tunnel_vision_stays_and_a_scanner_switches_or_leaves() =>
        AssertDiverge(Acts(p => p.Focus == FocusStyle.TunnelVision, WithTwoInSight), Acts(p => p.Focus == FocusStyle.Scanner, WithTwoInSight));

    /// <summary>One down, nobody else about, 20 rounds of 30 left.</summary>
    private static string? AfterAKill(ulong seed)
    {
        Stage s = new(seed) { Ammo = 20 };
        s.Play(3);
        s.Bot.Combat.PostKillUntil = s.World.Now + 0.5;
        bool reloaded = false;
        s.Play(3, () =>
        {
            for (int i = 0; i < s.Act.Count; i++)
                reloaded |= (s.Act.Records[i].Held & Reload) != 0;
            return reloaded;
        });
        return reloaded ? "reloaded" : "went on";
    }

    [Fact]
    public void After_a_kill_the_compulsive_reload_and_the_forgetful_do_not() =>
        AssertDiverge(Acts(p => p.Resources == ResourceHabit.Compulsive, AfterAKill), Acts(p => p.Resources == ResourceHabit.Forgetful, AfterAKill));

    /// <summary>A habit is what somebody nearly always does. Each kind does otherwise now and then, once in seven to ten times.</summary>
    [Fact]
    public void Nobody_keeps_to_a_habit_every_time()
    {
        static void AssertNearlyAlways(Func<PlayerProfile, bool> kind, Func<ulong, string?> act, string habit, float least = 0.80f)
        {
            string[] acts = Acts(kind, act);
            float kept = acts.Count(x => x == habit) / (float)acts.Length;
            Assert.True(kept > least && kept < 0.94f, $"{kept:P0} of {acts.Length} {habit}");
        }
        AssertNearlyAlways(p => p.Tempo == PushTempo.EntryFragger, AtADoorway, "went first");
        AssertNearlyAlways(p => p.Tempo == PushTempo.Baiter, AtADoorway, "let the friend go first");
        AssertNearlyAlways(p => p.Resources == ResourceHabit.Compulsive, AfterAKill, "reloaded");
        // One in fifteen of these reloads for some other reason as well: 80% over 4000 of them.
        AssertNearlyAlways(p => p.Resources == ResourceHabit.Forgetful, AfterAKill, "went on", least: 0.72f);
    }

    /// <summary>One objective changes hands before eight of them at the same instant: they do not think of it at the same instant.</summary>
    [Fact]
    public void Eight_told_of_one_change_take_it_in_over_seconds()
    {
        static (double Span, string Text) Told(ulong seed, bool on)
        {
            Stage s = new(seed, bots: 8, tune: t => t.DesyncedTiming = on);
            s.World.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 110, Y = 80, Radius = 3, OwnerTeam = 1, Progress = 1 }] });
            s.Play(8);
            foreach (Agent a in s.World.Agents)
                (a.Objectives.Role, a.Objectives.Site, a.Objectives.SiteReviewAt) = (Role.Attacker, 0, double.MaxValue);
            EventBatch flip = new();
            flip.Add(new EventRecord { Kind = EventKind.Objective, A = 0, B = 0, Value = 1 });
            double at = s.World.Now;
            s.World.OnEvents(flip);
            double[] took = [.. s.World.Agents.Select(a => a.Objectives.SiteReviewAt)], when = new double[8];
            s.Play(8, () =>
            {
                foreach (Agent a in s.World.Agents)
                    if (when[a.Slot] == 0 && a.Objectives.SiteReviewAt != took[a.Slot])
                        when[a.Slot] = s.World.Now - at;
                return when.All(w => w > 0);
            });
            return (when.Max() - when.Min(), string.Join(" ", when.Select(w => w.ToString("F1"))));
        }
        double on = 0, off = 0;
        for (ulong seed = 13; seed <= 18; seed++)
        {
            (double span, string text) = Told(seed, true);
            Assert.True(span >= 2.0, $"seed {seed}: all within {span:F1} s: {text}");
            on += span / 6;
            off += Told(seed, false).Span / 6;
        }
        Assert.True(on > off, $"{on:F1} s with it, {off:F1} s without");
    }

    /// <summary>Feet are planted, or they go; they do not change their mind every tick.</summary>
    [Fact]
    public void Feet_never_flicker_between_standing_and_going()
    {
        int planted = 0, going = 0;
        for (ulong seed = 1; seed <= 60; seed++)
        {
            Stage s = new(seed);
            s.Body(9, 1, new Vector2(60 + 14 + seed % 5 * 8, 80), MathF.PI);
            List<(FeetBy By, double At)> changes = [];
            s.Play(12, () =>
            {
                if (s.Bot.Goal != Goal.Engage)
                    return false;
                FeetBy by = s.Bot.Style.By;
                planted += by == FeetBy.Plant ? 1 : 0;
                going += by == FeetBy.Style ? 1 : 0;
                if (changes.Count == 0 || changes[^1].By != by)
                    changes.Add((by, s.World.Now));
                return false;
            });
            for (int i = 2; i < changes.Count; i++)
                Assert.False(changes[i].By == changes[i - 2].By && changes[i].At - changes[i - 2].At < 0.1 && (changes[i].By == FeetBy.Plant || changes[i - 1].By == FeetBy.Plant),
                    $"seed {seed}: {changes[i - 2].By}, {changes[i - 1].By}, {changes[i].By} within {changes[i].At - changes[i - 2].At:F2} s");
        }
        Assert.True(planted > 300 && going > 300, $"{planted} ticks planted, {going} by a way of fighting");
    }

    /// <summary>With the four switches off nothing of it is there. (That whole matches are the same as before is held by recordings: DeterminismParityTests, BB_PARITY.)</summary>
    [Fact]
    public void With_the_switches_off_none_of_it_happens()
    {
        for (ulong seed = 1; seed <= 12; seed++)
        {
            Stage s = new(seed, tune: t => t.StickySignatures = t.SkillTierHabits = t.CognitiveExecution = t.DesyncedTiming = false);
            s.Body(9, 1, Far, MathF.PI);
            s.Play(2);
            s.Set(1, b => b with { Health = 120 });
            s.Hit(1, 9, Vector2.UnitX);
            s.Play(3);
            WaysState none = new();
            none.ResetForSpawn();
            Assert.Equal((0L, 0L, 0L, 0), (s.World.Stats.FeetChanges, s.World.Stats.NewcomerTicks, s.World.Stats.CornerStops, s.World.Stats.Choices.Count));
            Assert.Equal((FeetBy.None, none.HitWeighed, none.CueAt, none.FlockAt), (s.Bot.Style.By, s.Bot.Ways.HitWeighed, s.Bot.Ways.CueAt, s.Bot.Ways.FlockAt));
        }
    }
}
