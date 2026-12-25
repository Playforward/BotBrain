using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;
using Microsoft.Data.Sqlite;

namespace BotBrain.Tests;

/// <summary>What each player knows, remembers and takes into its head for itself (V2-F).</summary>
public sealed class BeliefMemorySideQuestTests
{
    private const int Hz = 30, Side = 160;
    private const uint Fire = 1u << 0, Sprint = 1u << 1, Crouch = 1u << 3;

    /// <summary>320 m of open ground with walls standing about on it, in cells of 2 m.</summary>
    private static readonly byte[] Blocked = Walls();
    private static readonly GridMap Map = new("own-knowledge", Side, Side, 2f, Blocked,
        [new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(40, 160), 3f, 0f), new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(280, 160), 3f, MathF.PI),
            .. Enumerable.Range(0, 9).Select(i => new MapPoint(MapPointKind.Interest, 0, (byte)(10 + i), new Vector2(90 + i % 3 * 70, 80 + i / 3 * 80), 3f, 0f))]);

    private static byte[] Walls()
    {
        byte[] blocked = new byte[Side * Side];
        for (int i = 0; i < Side; i++)
            blocked[i] = blocked[(Side - 1) * Side + i] = blocked[i * Side] = blocked[i * Side + Side - 1] = 1;
        for (int x = 14; x < Side - 10; x += 18)
            for (int y = 12; y < Side - 10; y += 16)
                for (int k = 0; k < 6; k++)
                    blocked[(x / 18 % 2 == 0 ? y : y + k) * Side + (x / 18 % 2 == 0 ? x + k : x)] = 1;
        return blocked;
    }

    internal static Manifest Game() => new()
    {
        Title = "own-knowledge", Build = "1", TickHz = Hz, LookOutput = "stick",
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

    /// <summary>Bots that walk and turn as their sticks say, among bodies that stand where they are put.</summary>
    private sealed class Stage
    {
        public readonly World World;
        public readonly List<EntityRecord> Bodies = [];
        public readonly ActFrame Act = new();
        private readonly ObserveFrame _seen = new();
        private readonly int _bots;
        private uint _tick;
        public float Now => _tick / (float)Hz;

        public Stage(ulong seed, int bots = 1, Action<IndividualityTuning>? tune = null, Vector2[]? at = null)
        {
            TuningProfile tuning = new();
            tune?.Invoke(tuning.Individuality);
            World = new World(1, Game(), Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
            for (int i = 0; i < bots; i++)
            {
                World.AddAgent(i, 0);
                Body((uint)i + 1, 0, at?[i] ?? new Vector2(40, 160 + 3 * i), 0);
            }
            _bots = bots;
        }

        public Agent Bot => World.Agents[0];

        public void Body(uint id, byte team, Vector2 at, float yaw) => Bodies.Add(new EntityRecord
        {
            Id = id, Kind = EntityKind.Player, Team = team, Flags = EntityFlags.Alive, X = at.X, Y = at.Y, Yaw = yaw, Health = 254, HeldItem = 1,
        });

        public Vector2 At(uint id) => Bodies.Find(b => b.Id == id) is var b ? new Vector2(b.X, b.Y) : default;

        public void Set(uint id, Func<EntityRecord, EntityRecord> change)
        {
            int i = Bodies.FindIndex(b => b.Id == id);
            Bodies[i] = change(Bodies[i]);
        }

        public void Dies(uint victim, uint by)
        {
            EventBatch e = new();
            Vector2 way = Vector2.Normalize(At(by) - At(victim) + new Vector2(0.01f, 0));
            if (by != 0)
                e.Add(new EventRecord { Kind = EventKind.Damage, A = victim, B = by, X = way.X, Y = way.Y, Value = 254 });
            e.Add(new EventRecord { Kind = EventKind.Death, A = victim, B = by, C = 1 });
            World.OnEvents(e);
            Set(victim, b => b with { Flags = 0, Health = 0 });
        }

        public void Up(uint id, Vector2 at) => Set(id, b => b with { Flags = EntityFlags.Alive, Health = 254, X = at.X, Y = at.Y });

        public void Play(float seconds, Func<bool>? until = null)
        {
            for (int n = 0; n < seconds * Hz; n++)
            {
                _tick++;
                (_seen.Tick, _seen.TimeMs, _seen.EntityCount, _seen.AgentCount) = (_tick, _tick * 1000 / Hz, (ushort)Bodies.Count, (ushort)_bots);
                for (int i = 0; i < Bodies.Count; i++)
                    _seen.Entities[i] = Bodies[i];
                for (int i = 0; i < _bots; i++)
                    _seen.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)i + 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
                (Act.Count, Act.CommandCount) = (0, 0);
                World.Tick(_seen, Act);
                for (int i = 0; i < Act.Count; i++)
                    Move(Act.Records[i]);
                if (until?.Invoke() == true)
                    return;
            }
        }

        private void Move(ActRecord act)
        {
            EntityRecord b = Bodies[act.Slot];
            if ((b.Flags & EntityFlags.Alive) == 0)
                return;
            float right = act.Axis0 / 32767f, ahead = act.Axis1 / 32767f, look = act.Axis2 / 32767f;
            b.Yaw = MathF.IEEERemainder(b.Yaw - MathF.CopySign(look * look, look) * 220f * MathF.PI / 180f / Hz, MathF.Tau);
            float speed = (act.Held & Crouch) != 0 ? 2f : (act.Held & Sprint) != 0 ? 6.5f : 4.2f;
            Vector2 f = new(MathF.Cos(b.Yaw), MathF.Sin(b.Yaw)), v = (f * ahead + new Vector2(f.Y, -f.X) * right) * speed;
            Vector2 to = new Vector2(b.X, b.Y) + v / Hz;
            static bool Open(Vector2 p) => Blocked[(int)(p.Y / 2) * Side + (int)(p.X / 2)] == 0;
            if (!Open(to))
                to = Open(new Vector2(to.X, b.Y)) ? new Vector2(to.X, b.Y) : Open(new Vector2(b.X, to.Y)) ? new Vector2(b.X, to.Y) : new Vector2(b.X, b.Y);
            (b.Vx, b.Vy) = ((to.X - b.X) * Hz, (to.Y - b.Y) * Hz);
            (b.X, b.Y) = (to.X, to.Y);
            Bodies[act.Slot] = b;
        }
    }

    private static NavigationSystem.WayTaste TasteOf(Agent a, double now, float trapCost = 3f) =>
        new(1, 2, 0f, 0f, 1f, default, false, new(), [], 35f, 25f) { Beliefs = a.Knows.Beliefs, Spots = a.Knows.Spots, Now = now, TrapCost = trapCost };

    // ---- F1 ----

    [Fact]
    public void Two_of_one_side_thirty_metres_apart_believe_different_things()
    {
        // The first sees somebody ten metres before it; the second stands thirty metres off, behind walls, and is no friend of the first.
        Stage s = new(5, bots: 2, at: [new(60, 64), new(60, 98)]);
        (Agent one, Agent other) = (s.World.Agents[0], s.World.Agents[1]);
        one.Social.Party = other.Social.Party = -1;
        Vector2 there = new(66, 66);
        one.Knows.GlanceAt = other.Knows.GlanceAt = double.MaxValue;
        s.World.Mind.Met(one, new Vector3(there, 0), seen: true);
        Assert.True(one.Mind.HeatAt(there) > 0.9f);
        Assert.Equal(0f, other.Mind.HeatAt(there));
        Assert.True(one.Mind.PrivateDangerAt(new Vector3(there, 0)) > 0.9f);
        // What it costs each to walk there.
        (double now, GridMap map) = (0, Map);
        Assert.True(TasteOf(one, now).Cost(map, 1f)(there) > 1.5f * TasteOf(other, now).Cost(map, 1f)(there));

        // A friend is told, for a little less.
        WorldContext.Party friends = new(0, 3, 2, null) { Closed = true };
        friends.Members.AddRange([one, other]);
        s.World.Ctx.Parties.Add(friends);
        one.Social.Party = other.Social.Party = 3;
        s.World.Mind.Met(one, new Vector3(there, 0), seen: true);
        Assert.InRange(other.Mind.HeatAt(there), 0.5f, 0.9f);
        Assert.Equal(BeliefSource.Callout, other.Knows.Beliefs.Held[0].Source);
    }

    // ---- The rings ----

    [Fact]
    public void Eight_and_no_more_are_kept_the_ones_that_matter_and_nothing_is_allocated()
    {
        Stage s = new(7);
        Agent a = s.Bot;
        MindSystem mind = s.World.Mind;
        mind.RememberSpot(a, new Vector3(30, 30, 0), 1f, kills: 1);
        mind.RememberSpot(a, new Vector3(32, 30, 0), 1f, kills: 1); // the same place: twice
        mind.RememberSpot(a, new Vector3(130, 30, 0), -1f, deaths: 1);
        mind.RememberSpot(a, new Vector3(130, 33, 0), -1f, deaths: 1);
        mind.RememberSpot(a, new Vector3(80, 130, 0), 5f);
        mind.Learn(a, new Vector3(80, 80, 0), 100f, BeliefSource.Direct);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Vector3 at = new(5 + i * 37 % 150, 60 + i * 53 % 50, 0);
            mind.Learn(a, at, 0.6f, BeliefSource.MinimapGlance);
            mind.RememberSpot(a, at, i % 2 == 0 ? 0.01f : -0.01f);
        }
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.Equal(8, a.Knows.Beliefs.Count);
        Assert.Equal(8, a.Knows.Spots.Count);
        Span<MemorySpot> spots = a.Knows.Spots.Held;
        Assert.Contains(spots.ToArray(), p => p.Kills == 2 && Vector2.Distance(new(p.At.X, p.At.Y), new(30, 30)) < 3);
        Assert.Contains(spots.ToArray(), p => p.Deaths == 2 && p.Trap);
        Assert.Contains(spots.ToArray(), p => p.Valence > 4.9f);
        Span<PrivateBelief> beliefs = a.Knows.Beliefs.Held;
        Assert.Contains(beliefs.ToArray(), b => b.Danger >= 100f);
    }

    [Fact]
    public void Eight_lasting_places_are_not_pushed_out_by_one_more_thing()
    {
        Stage s = new(8);
        for (int i = 0; i < 8; i++)
            s.World.Mind.RememberSpot(s.Bot, new Vector3(10 + 18 * i, 20, 0), 0.1f, kills: 2);
        s.World.Mind.RememberSpot(s.Bot, new Vector3(80, 120, 0), 3f, kills: 1);
        Assert.All(((Span<MemorySpot>)s.Bot.Knows.Spots.Held).ToArray(), p => Assert.Equal(2, p.Kills));
        Assert.Equal(1, s.World.Stats.EpisodesLost);
    }

    [Fact]
    public async Task A_route_search_goes_by_what_was_known_when_it_was_asked_for()
    {
        Stage s = new(9);
        Agent a = s.Bot;
        MindSystem mind = s.World.Mind;
        CancellationToken ct = TestContext.Current.CancellationToken;
        Vector2[] probes = [.. Enumerable.Range(0, 200).Select(i => new Vector2(3 + i * 29 % 150, 3 + i * 41 % 150))];
        List<Task> jobs = [];
        for (int round = 0; round < 400; round++)
        {
            for (int k = 0; k < 4; k++)
            {
                Vector3 at = new(5 + (round * 7 + k * 31) % 150, 5 + (round * 13 + k * 17) % 150, 0);
                mind.Learn(a, at, 1f, BeliefSource.Direct);
                mind.RememberSpot(a, at, -1f, deaths: 2);
            }
            NavigationSystem.WayTaste taste = TasteOf(a, 0);
            Func<Vector2, float> cost = taste.Cost(Map, 1f);
            float[] now = [.. probes.Select(cost)];
            // Worked out again on a worker, while the player goes on learning.
            jobs.Add(Task.Run(() =>
            {
                Func<Vector2, float> again = taste.Cost(Map, 1f);
                for (int i = 0; i < probes.Length; i++)
                    Assert.Equal(now[i], again(probes[i]));
            }, ct));
        }
        await Task.WhenAll(jobs);
    }

    // ---- F2 ----

    [Fact]
    public void One_players_hot_spot_and_anothers_trap_are_their_own()
    {
        Stage s = new(11, bots: 2);
        (Agent a, Agent b) = (s.World.Agents[0], s.World.Agents[1]);
        foreach (Agent x in (Agent[])[a, b])
        {
            x.Char = x.Char with { Stubborn = 0.2f, Spiteful = 0.2f };
            x.Wants.Agenda = MatchAgenda.JustVibing;
        }
        (Vector2 hot, Vector2 bridge) = (new(100, 40), new(80, 80));
        for (int i = 0; i < 2; i++)
        {
            s.World.Mind.RememberSpot(a, new Vector3(hot, 0), 1f, kills: 1);
            s.World.Mind.RememberSpot(b, new Vector3(bridge, 0), -1f, deaths: 1);
        }
        Assert.True(a.Mind.MemoryFactor(hot) > 1.8f, $"{a.Mind.MemoryFactor(hot)}");
        Assert.Equal(1f, a.Mind.MemoryFactor(bridge));
        Assert.Equal(1f, b.Mind.MemoryFactor(hot));
        if (s.World.Mind.MannerNow(b) != AttackManner.Rush)
            Assert.True(b.Mind.MemoryFactor(bridge) < 0.7f, $"{b.Mind.MemoryFactor(bridge)}");
        Assert.True(a.Mind.EpisodicValenceAt(new Vector3(hot, 0)) > 0.5f && b.Mind.EpisodicValenceAt(new Vector3(bridge, 0)) < -0.5f);
        // On foot: three times as dear again over the bridge for the one, nothing for the other.
        float[] Costs(Agent x)
        {
            Func<Vector2, float> cost = TasteOf(x, 0).Cost(Map, 1f); // one at a time on a thread: they share its scratch
            return [cost(bridge), cost(hot)];
        }
        (float[] forA, float[] forB) = (Costs(a), Costs(b));
        Assert.InRange(forB[0] - forA[0], 2.7f, 3.1f);
        Assert.InRange(forB[1] - forA[1], -0.1f, 0.1f);
    }

    /// <summary>One death puts off the timid, the more so the more timid, and not those who rush; and it pales, where two at one place do not.</summary>
    [Fact]
    public void One_death_puts_off_the_timid_and_pales_two_stay()
    {
        Stage s = new(4);
        Vector2 spot = new(100, 100);
        Agent Made(Func<Persona, bool> like)
        {
            ulong seed = 1;
            while (!like(Persona.Generate(seed)))
                seed++;
            Agent a = new(0, 0, Persona.Generate(seed));
            a.Wants.Agenda = MatchAgenda.PlayToWin;
            return a;
        }
        float Factor(Agent a, int deaths)
        {
            for (int i = 0; i < deaths; i++)
                s.World.Mind.RememberSpot(a, new Vector3(spot, 0), -1f, deaths: 1);
            return s.World.Mind.MemoryFactor(a, spot);
        }
        float rusher = Factor(Made(p => MindSystem.MannerOf(p) == AttackManner.Rush), 1), deep = Factor(Made(p => p.Boldness <= -1.2f), 1),
            mild = Factor(Made(p => p.Boldness is >= -0.6f and <= -0.2f && MindSystem.MannerOf(p) != AttackManner.Rush), 1);
        Assert.True(rusher >= 1f && deep < mild && mild < 1f, $"rusher {rusher:F2}, deeply timid {deep:F2}, mildly {mild:F2}");
        Agent once = Made(p => p.Boldness <= -1.2f), twice = Made(p => p.Boldness <= -1.2f);
        twice.Char = twice.Char with { Stubborn = 0.2f, Spiteful = 0.2f };
        (float onceNow, float twiceNow) = (Factor(once, 1), Factor(twice, 2));
        s.Play(420);
        (float onceLater, float twiceLater) = (s.World.Mind.MemoryFactor(once, spot), s.World.Mind.MemoryFactor(twice, spot));
        Assert.True(onceLater > onceNow + 0.15f && onceLater > 0.9f, $"one death: {onceNow:F2} then, {onceLater:F2} seven minutes on");
        Assert.True(twiceNow < 0.5f && twiceLater < 0.75f, $"two: {twiceNow:F2} then, {twiceLater:F2} seven minutes on");
    }

    // ---- F3 ----

    /// <summary>Killed twice from the same place by the same player: the ones given to it go wide round, wait close by, and get them.</summary>
    [Fact]
    public void Killed_twice_by_one_player_some_go_round_the_side_and_get_them()
    {
        int began = 0, crept = 0, done = 0;
        string why = "";
        for (ulong seed = 1; seed <= 200 && began < 12; seed++)
        {
            if (Persona.Generate(seed).Profile is null)
                continue;
            Stage s = new(seed);
            Agent a = s.Bot;
            if (a.P.Profile!.Spite < 0.55f)
                continue;
            a.Char = a.Char with { Sly = 1f };
            a.Social.Party = -1;
            Vector2 them = new(135, 163);
            s.Body(2, 1, them, MathF.PI); // looking the way it came the last times
            s.Play(0.5f);
            for (int life = 0; life < 2; life++)
            {
                s.Up(1, new Vector2(108, 163));
                s.Play(0.3f);
                s.Dies(1, 2);
                s.Play(1f);
            }
            // Out of its sight at the spawn.
            s.Up(1, new Vector2(40, 160));
            s.Play(0.2f);
            if (!a.Quest.On(SideQuestKind.SneakyRevenge))
            {
                why += $"{seed}:{a.Goal} {a.Mind.Nemesis(out _, out _, out int n)} {n} roam {s.World.Ctx.RoamFlow?.Length} {a.Mind.QuestAppetite(SideQuestKind.SneakyRevenge):F2} ";
                continue;
            }
            began++;
            float wide = 0;
            bool waited = false;
            s.Play(75, () =>
            {
                Vector2 at = s.At(1), to = them - at;
                wide = MathF.Max(wide, MathF.Abs(at.Y - 162));
                waited |= a.Quest.Now.Stage == SideQuestStage.Execute;
                float d = to.Length();
                if ((s.Act.Records[0].Held & Fire) != 0 && d < 45 && MathF.Abs(MathF.IEEERemainder(MathF.Atan2(to.Y, to.X) - s.Bodies[0].Yaw, MathF.Tau)) * d < 0.6f)
                    s.Dies(2, 1);
                return !a.Quest.Active;
            });
            if (waited && wide > 15)
                crept++;
            if (a.Quest.Now.Stage == SideQuestStage.Complete)
                done++;
            why += $"{seed}:{a.Quest.Note} {wide:F0} m ";
        }
        Assert.True(began >= 12 && crept >= 6 && done >= 6, $"{why}; {began} set out, {crept} went wide and crept in, {done} got them");
    }

    /// <summary>An unseen back at 22 m: the sly come nearer without a shot, and shoot when it turns or when they are close.</summary>
    [Fact]
    public void Behind_somebody_who_has_not_seen_it_the_sly_hold_their_fire_and_close_in()
    {
        int sneaks = 0, nearer = 0;
        string why = "";
        for (ulong seed = 1; seed <= 120 && sneaks < 15; seed++)
        {
            Stage s = new(seed);
            Agent a = s.Bot;
            a.Char = a.Char with { Sly = 1f };
            a.Social.Party = -1;
            s.Up(1, new Vector2(120, 172));
            s.Play(6);
            Vector2 them = s.At(1) + new Vector2(MathF.Cos(s.Bodies[0].Yaw), MathF.Sin(s.Bodies[0].Yaw)) * 22;
            if (them.X is < 5 or > 315 || them.Y is < 5 or > 315 || Blocked[(int)(them.Y / 2) * Side + (int)(them.X / 2)] != 0)
                continue;
            s.Body(2, 1, them, s.Bodies[0].Yaw); // back to it
            s.Play(4, () => a.Quest.On(SideQuestKind.OpportunisticBackstab) || (s.Act.Records[0].Held & Fire) != 0);
            if (!a.Quest.On(SideQuestKind.OpportunisticBackstab))
            {
                why += $"{seed}:{s.Bot.Goal} g{s.Bot.Quest.BackAsked} {s.World.Ctx.Scaled(1f):F2} ";
                continue;
            }
            sneaks++;
            float first = float.NaN;
            s.Play(12, () =>
            {
                if ((s.Act.Records[0].Held & Fire) != 0)
                    first = Vector2.Distance(s.At(1), them);
                return !float.IsNaN(first);
            });
            if (first <= 14)
                nearer++;
            why += $"{seed}:shot at {first:F0} {a.Quest.Note} ";
        }
        Assert.True(sneaks >= 15 && nearer >= 0.7f * sneaks, $"{why}; {sneaks} held their fire, {nearer} of them shot from close by");
    }

    /// <summary>Killed twice where it spawned: into a corner the killers did not see into, low, eyes on where they come from, for 20 to 35 seconds.</summary>
    [Fact]
    public void Killed_twice_at_its_spawn_some_sit_in_a_corner_by_it()
    {
        int began = 0, sat = 0;
        string why = "";
        for (ulong seed = 1; seed <= 80 && began < 12; seed++)
        {
            Stage s = new(seed);
            Agent a = s.Bot;
            a.Social.Party = -1;
            s.Body(2, 1, new Vector2(84, 163), MathF.PI);
            s.Body(3, 1, new Vector2(84, 167), MathF.PI);
            s.Play(0.5f);
            for (uint life = 0; life < 2; life++)
            {
                s.Up(1, new Vector2(40, 160));
                s.Play(1);
                s.Dies(1, 2 + life);
                s.Play(1);
            }
            foreach (uint gone in (uint[])[2, 3])
                s.Set(gone, b => b with { X = 300, Y = 300 });
            s.Up(1, new Vector2(40, 160));
            s.Play(0.2f);
            if (!a.Quest.On(SideQuestKind.CornerAmbush))
                continue;
            began++;
            double from = 0;
            bool low = false;
            s.Play(75, () =>
            {
                if (a.Quest.WaitUntil > 0 && from == 0)
                    from = s.Now;
                low |= a.Quest.WaitUntil > 0 && (s.Act.Records[0].Held & Crouch) != 0;
                return !a.Quest.Active;
            });
            why += $"{seed}: {a.Quest.Note} after {(from > 0 ? s.Now - from : 0):F0} s; ";
            if (from > 0 && low && a.Quest.Now.Stage == SideQuestStage.Complete && s.Now - from is > 19 and < 36
                && !Map.LineOfSight(new Vector2(84, 167), new Vector2(a.Quest.Hide.X, a.Quest.Hide.Y)))
                sat++;
        }
        Assert.True(began >= 12 && sat >= 8, $"{began} set out, {sat} sat it out: {why}");
    }

    /// <summary>On a long walk past a vehicle standing empty: those given to it take the wheel and are off.</summary>
    [Fact]
    public void Some_take_an_empty_vehicle_for_a_ride()
    {
        int began = 0, drove = 0;
        string why = "";
        for (ulong seed = 1; seed <= 60 && began < 4; seed++)
        {
            Simulation sim = DriveTests.FieldWithPost(out _);
            float ground = sim.Map.GroundAt(new Vector2(44, 128));
            sim.Vehicles = DriveTests.Vehicles(sim, FormattableString.Invariant($$"""{ "class": 0, "team": 0, "x": 44, "y": 128, "z": {{ground}}, "yaw_deg": 0, "eye_m": 2.6 }"""));
            SandboxVehicles.SimVehicle apc = sim.Vehicles.All[0];
            Vector3 home = apc.Position;
            sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 122));
            bool went = false, sat = false;
            World world = DriveTests.Run(sim, 30 * 45, (_, w, _) =>
            {
                went |= w.Agents[0].Quest.On(SideQuestKind.JoyrideImpulse);
                sat |= w.Agents[0].Quest.On(SideQuestKind.JoyrideImpulse) && w.Agents[0].Quest.Now.Stage == SideQuestStage.Execute;
            }, seed);
            if (!went)
                continue;
            began++;
            float far = Vector2.Distance(new(apc.Position.X, apc.Position.Y), new(home.X, home.Y));
            why += $"{seed}: {(sat ? "sat down" : "never sat")}, {far:F0} m, {world.Agents[0].Quest.Note}; ";
            if (sat && far > 40)
                drove++;
        }
        Assert.True(began >= 4 && drove >= 3, $"{began} wanted a ride, {drove} drove off: {why}");
    }

    [Fact]
    public void One_thing_at_a_time_and_what_calls_it_away_ends_it()
    {
        Stage s = new(3);
        Agent a = s.Bot;
        s.Play(1);
        MindSystem mind = s.World.Mind;
        Assert.True(mind.StartQuest(a, SideQuestKind.CornerAmbush, 0, new Vector3(30, 80, 0), 500, "test"));
        Assert.InRange(a.Quest.Now.ExpiresAt, s.Now + 24, s.Now + 76);
        Assert.False(mind.StartQuest(a, SideQuestKind.SneakyRevenge, 2, default, 60, "test"));
        Assert.Equal("CornerAmbush", a.Mind.SideQuest!.Value.Kind);
        s.Dies(1, 0);
        s.Play(0.2f);
        Assert.Equal(SideQuestStage.Abandon, a.Quest.Now.Stage);
        Assert.Null(a.Mind.SideQuest);
        Assert.True(a.Quest.NextAt > s.Now + 30);
    }

    // ---- F4 ----

    [Fact]
    public void A_roster_from_before_opens_and_places_go_from_night_to_night()
    {
        string path = Path.Combine(Path.GetTempPath(), $"botbrain-favorites-{Guid.NewGuid():N}.db");
        try
        {
            string account;
            using (RosterStore made = new(path, poolSize: 24, seed: 5))
                account = made.AllPersonas()[0].AccountId;
            using (SqliteConnection db = new($"Data Source={path};Pooling=False"))
            {
                // As an older brain left it.
                db.Open();
                using SqliteCommand drop = db.CreateCommand();
                drop.CommandText = "ALTER TABLE roster_personas DROP COLUMN map_favorites;";
                drop.ExecuteNonQuery();
            }
            List<RosterEntry> old;
            using (RosterStore store = new(path, poolSize: 24, seed: 5))
            {
                old = store.AllPersonas();
                Assert.Equal(24, old.Count);
                Assert.All(old, e => Assert.Null(e.MapFavorites));
                for (int m = 0; m < 10; m++)
                    store.RecordFavorites([(account, new MapFavorite($"level-{m}", [new(m, 1, 2), new(m, 3, 4), new(m, 5, 6)]))]);
                store.RecordFavorites([(account, new MapFavorite("level-5", [new(55, 5, 5)]))]);
            }
            using (RosterStore store = new(path, poolSize: 24, seed: 5))
            {
                RosterEntry e = store.FindByAccount(account)!;
                Assert.Equal(["level-5", "level-9", "level-8", "level-7", "level-6", "level-4", "level-3", "level-2"], e.MapFavorites!.Select(m => m.Map));
                Assert.Equal([new FavoriteSpot(55, 5, 5)], e.MapFavorites![0].Spots);
                Assert.Equal(2, e.MapFavorites[1].Spots.Count);
                Assert.Equal(old.Count(x => x.AccountId != account), store.AllPersonas().Count(x => x.MapFavorites is null));
                Assert.Equal(e.Name, old.First(x => x.AccountId == account).Name);
            }
            using (SqliteConnection db = new($"Data Source={path};Pooling=False"))
            {
                db.Open();
                using SqliteCommand spoil = db.CreateCommand();
                spoil.CommandText = "UPDATE roster_personas SET map_favorites = '{not a list';";
                spoil.ExecuteNonQuery();
            }
            using (RosterStore store = new(path, poolSize: 24, seed: 5))
                Assert.All(store.AllPersonas(), e => Assert.Null(e.MapFavorites));
        }
        finally
        {
            foreach (string end in (string[])["", "-wal", "-shm"])
                File.Delete(path + end);
        }
    }

    [Fact]
    public void A_place_it_liked_last_time_draws_it_from_the_start()
    {
        Stage s = new(12);
        Vector2 liked = new(120, 60);
        s.World.Mind.SeedFavorites(s.Bot, [new MapFavorite("elsewhere", [new(30, 30, 0)]), new MapFavorite(Map.Id, [new(liked.X, liked.Y, 0)])]);
        Assert.Equal(1, s.Bot.Knows.Spots.Count);
        Assert.True(s.Bot.Mind.MemoryFactor(liked) > 1.8f);
        Assert.Equal(1f, s.Bot.Mind.MemoryFactor(new Vector2(30, 30)));
    }

    /// <summary>A roster edited by hand may hold more places, or the level more than once: no more are taken than there is room for.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Too_many_favourite_places_do_no_harm(bool episodes)
    {
        Stage s = new(12, tune: t => t.EpisodicMemory = episodes);
        FavoriteSpot[] many = [.. Enumerable.Range(0, 9).Select(i => new FavoriteSpot(20 + 30 * i, 60, 0))];
        s.World.Mind.SeedFavorites(s.Bot, [.. Enumerable.Range(0, 6).Select(i => new MapFavorite(Map.Id, [.. many.Skip(i)]))]);
        Assert.InRange(episodes ? s.Bot.Knows.Spots.Count : s.Bot.Social.GoodNoteCount, 2, episodes ? 8 : 4);
        s.Play(1);
        Assert.Equal(0, s.World.Stats.Faults);
    }

    /// <summary>Up again beside somebody it knows well: a crouch or two at them, once, and not at a stranger.</summary>
    [Fact]
    public void Good_friends_nod_at_the_spawn()
    {
        int nods = 0, strangers = 0;
        for (ulong seed = 1; seed <= 30; seed++)
        {
            foreach (bool friend in (bool[])[true, false])
            {
                Stage s = new(seed);
                s.Body(2, 0, new Vector2(43, 160), 0);
                s.Set(2, b => b with { Flags = EntityFlags.Alive | EntityFlags.Human });
                s.Play(0.2f);
                if (friend)
                    s.World.Mind.Relate(s.Bot, 2, 1f, 0, 0, default, 0);
                bool low = false;
                s.Play(6, () =>
                {
                    s.Set(2, b => b with { X = s.At(1).X + 2, Y = s.At(1).Y });
                    low |= s.World.Stats.SpawnNods > 0 && (s.Act.Records[0].Held & Crouch) != 0;
                    return false;
                });
                if (friend)
                    nods += s.World.Stats.SpawnNods == 1 && low ? 1 : 0;
                else
                    strangers += (int)s.World.Stats.SpawnNods;
            }
        }
        Assert.True(nods >= 12 && strangers == 0, $"{nods} of 30 nodded to a friend, {strangers} to a stranger");
    }

    // ---- Off ----

    /// <summary>That whole matches then play as before is measured against the build from before (iteration/sims/v2f-2026-12-24); here, that nothing of it stirs.</summary>
    [Fact]
    public void With_all_four_off_nobody_knows_remembers_or_is_up_to_anything()
    {
        Stage s = new(13, bots: 3, tune: i => i.PrivateBeliefs = i.EpisodicMemory = i.SideQuests = i.RosterMemory = false);
        s.Body(9, 1, new Vector2(90, 163), MathF.PI);
        s.Play(8);
        s.Dies(1, 9);
        s.Play(2);
        s.Up(1, new Vector2(40, 160));
        s.Play(8);
        BrainStats stats = s.World.Stats;
        Assert.Equal(0, stats.Beliefs.Sum() + stats.Episodes + stats.Quests.Sum() + stats.SpawnNods + stats.FavoritesKnown);
        Assert.All(s.World.Agents, a => Assert.True(a.Knows.Beliefs.Count == 0 && a.Knows.Spots.Count == 0 && !a.Quest.Active));
        Assert.Equal(1, s.Bot.Social.DeathNoteCount);
    }
}
