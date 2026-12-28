using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Nobody walks to and fro on one spot (NavigationSystem.Circling.cs), rescues are seen through, and a grenade at an objective is followed by more than one.</summary>
public sealed class CirclingTests
{
    private const int SmokeItem = 40, FragItem = 41, RocketItem = 42;

    private static GridMap Field()
    {
        const int w = 80;
        byte[] blocked = new byte[w * w];
        for (int i = 0; i < w; i++)
            blocked[i] = blocked[(w - 1) * w + i] = blocked[i * w] = blocked[i * w + w - 1] = 1;
        return new GridMap("circling-test", w, w, 2f, blocked,
            [new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(20, 80), 3f, 0f), new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(140, 80), 3f, MathF.PI)]);
    }

    private static World Attackers(int count, TuningProfile tuning, ulong seed)
    {
        GridMap map = Field();
        ItemSheet[] items =
        [
            new() { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] },
            new() { Id = SmokeItem, Class = "", Use = "throw", Effects = ["smoke"], AreaM = 6f, ThrowMS = 18f, LoftDeg = 10f },
            new() { Id = FragItem, Class = "", Use = "throw", Effects = ["blast"], BlastM = 8f, ThrowMS = 18f, LoftDeg = 10f },
            new() { Id = RocketItem, Class = "", Use = "aim_fire", Effects = ["blast"], BlastM = 5f, ProjectileMS = 80f },
        ];
        Manifest manifest = new()
        {
            Title = "circling-test", Build = "1", TickHz = 30, LookOutput = "stick",
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            GoalKinds = [GoalKinds.InteractTarget],
            KitCatalog = [.. items.Select(i => i.ToKit())],
            Controls =
            [
                new ControlContract
                {
                    ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact", "use_item"],
                    Look = new LookSpec(), Move = new MoveSpec { WalkMS = 4.2f, SprintMS = 6.5f, CrouchMS = 2f },
                },
            ],
        };
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        world.SetGoals(new GoalsMessage { Goals = [new InteractTargetGoal { Id = 0, X = 100, Y = 80, Radius = 3, OwnerTeam = 1, Progress = 1f }] });
        for (int i = 0; i < count; i++)
        {
            world.AddAgent(i, 0);
            world.Agents[i].Objectives.Role = Role.Attacker;
            world.Agents[i].Objectives.Site = 0;
        }
        return world;
    }

    /// <summary>Plays with bodies moved by hand: where each is at a time.</summary>
    private static void Play(World world, float seconds, Func<int, float, Vector2> at, Action<int>? each = null, ObserveFrame? obs = null)
    {
        obs ??= new ObserveFrame();
        ActFrame act = new();
        uint start = obs.Tick;
        for (int k = 1; k <= seconds * 30; k++)
        {
            float t = k / 30f;
            int n = world.Agents.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 p = at(i, t), v = (p - at(i, t - 1 / 30f)) * 30f;
                obs.Entities[i] = new EntityRecord { Id = (uint)(i + 1), Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = p.X, Y = p.Y, Vx = v.X, Vy = v.Y, Yaw = MathF.Atan2(v.Y, v.X), Health = 254 };
                obs.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)(i + 1), ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            }
            obs.EntityCount = obs.AgentCount = (ushort)n;
            obs.Tick = start + (uint)k;
            obs.TimeMs = obs.Tick * 1000 / 30;
            world.Tick(obs, act);
            each?.Invoke(k);
        }
    }

    [Theory]
    [InlineData(true, true, true)]    // round a circle of 1.2 m
    [InlineData(false, true, false)]  // straight on
    [InlineData(true, false, false)]  // switched off
    public void Going_round_on_one_spot_is_noticed_and_broken(bool round, bool on, bool noticed)
    {
        TuningProfile tuning = new();
        tuning.Navigation.StopCircling = on;
        World world = Attackers(4, tuning, 7);
        bool settled = false;
        Play(world, 12, (i, t) => round
            ? new Vector2(40, 50 + 15 * i) + 1.2f * new Vector2(MathF.Cos(t * 2.5f), MathF.Sin(t * 2.5f))
            : new Vector2(25 + 3.5f * t, 50 + 15 * i), _ => settled |= world.Agents.Any(a => a.Nav.SettledUntil > world.Now));
        Assert.Equal(noticed, world.Stats.CirclingRecoveries.Sum() > 0);
        Assert.Equal(noticed, settled);
    }

    /// <summary>Somebody walking east at 4 m/s from (40, 50), and the shooter's rules put to it.</summary>
    private static (World World, Agent Walker, Vector2 At) Walking(bool keeps, ulong seed = 7)
    {
        TuningProfile tuning = new();
        tuning.Navigation.KeepsItsWay = keeps;
        World world = Attackers(1, tuning, seed);
        Play(world, 2, (_, t) => new Vector2(32 + 4 * t, 50));
        return (world, world.Agents[0], new Vector2(40, 50));
    }

    /// <summary>
    /// The first cause of pacing to and fro (2026-12-28): another job a little better a few seconds after one was begun, and
    /// the old one again after that. Both are let be for a while; what cannot wait is not.
    /// </summary>
    [Theory]
    [InlineData(true, 3, "Hunt", "Repair")]    // just begun: kept
    [InlineData(true, 60, "Hunt", "Hunt")]     // long enough at it: the better one
    [InlineData(true, 3, "Assist", "Assist")]  // a friend down does not wait
    [InlineData(false, 3, "Hunt", "Hunt")]     // switched off
    public void A_job_just_begun_is_not_left_for_one_a_little_better(bool keeps, double since, string better, string chosen)
    {
        (World world, Agent a, Vector2 at) = Walking(keeps);
        world.Ctx.SetGoal(a, Goal.Repair);
        a.Nav.JobSince = world.Now - since;
        (a.Nav.LeftJob, a.Hunting.Reason) = (Goal.None, HuntReason.None);
        GoalCandidate[] jobs = [new() { Goal = Goal.Repair, Score = 0.5f, IntPayload = -1 }, new() { Goal = Enum.Parse<Goal>(better), Score = 0.6f, IntPayload = -1 }];
        Assert.Equal(chosen, jobs[world.Shooter.KeepsAtIt(a, at, jobs, 1, -1)].Goal.ToString());
    }

    [Fact]
    public void Nobody_goes_straight_back_to_the_job_they_just_left()
    {
        (World world, Agent a, Vector2 at) = Walking(keeps: true);
        world.Ctx.SetGoal(a, Goal.Repair);
        a.Nav.JobSince = world.Now - 60;
        (a.Nav.LeftJob, a.Nav.LeftJobAt, a.Hunting.Reason) = (Goal.Hunt, world.Now - 5, HuntReason.None);
        GoalCandidate[] jobs = [new() { Goal = Goal.Repair, Score = 0.5f, IntPayload = -1 }, new() { Goal = Goal.Hunt, Score = 0.6f, IntPayload = -1 }];
        Assert.Equal(0, world.Shooter.KeepsAtIt(a, at, jobs, 1, -1));
        a.Nav.LeftJobAt = world.Now - 60;
        Assert.Equal(1, world.Shooter.KeepsAtIt(a, at, jobs, 1, -1));
    }

    /// <summary>A way of its own, worked out while it walked, that leads back the way it came is not worth turning round for; one that leads on is.</summary>
    [Theory]
    [InlineData(true, -30, 0, true)]
    [InlineData(true, 30, 0, false)]
    [InlineData(true, 0, 30, false)] // off to the side is no turning back
    [InlineData(false, -30, 0, false)]
    public void Its_own_way_come_late_does_not_turn_a_walker_round(bool keeps, float dx, float dy, bool refused)
    {
        (World world, Agent a, Vector2 at) = Walking(keeps);
        a.Way.Points.Clear();
        a.Way.Points.AddRange([new Vector3(at, 0), new Vector3(at + new Vector2(dx, dy), 0)]);
        a.Way.Index = 1;
        Assert.Equal(refused, world.Nav.TurnsItRound(a, at));
    }

    /// <summary>A post drawn 40 m off runs out of time on the way to it: it is still gone to, and only then another is drawn.</summary>
    [Theory]
    [InlineData(true, 40, true)]
    [InlineData(true, 1, false)]   // there: its time is up
    [InlineData(true, -40, false)] // not walking to it
    [InlineData(false, 40, false)]
    public void A_post_does_not_run_out_on_the_way_there(bool keeps, float east, bool kept)
    {
        (World world, Agent a, Vector2 at) = Walking(keeps);
        a.Objectives.HasPost = true;
        a.Objectives.PostPoint = a.Nav.Steer = at + new Vector2(east, 0);
        a.Objectives.PostUntil = world.Now - 0.1;
        a.Nav.StuckRun = 0;
        world.Shooter.KeepPostOnTheWay(a, at);
        Assert.Equal(kept, a.Objectives.PostUntil > world.Now + 2);
    }

    /// <summary>What a grenade at the objective makes of six attackers waiting 30 m from it, over many crowds: how often fewer than two go in.</summary>
    private static (int Alone, int Drafted) AfterABlast(int item, int together)
    {
        int alone = 0, drafted = 0;
        for (ulong seed = 1; seed <= 24; seed++)
        {
            TuningProfile tuning = new();
            tuning.Commit.PushTogether = tuning.Commit.PushTogetherSmoke = together;
            World world = Attackers(4, tuning, seed);
            ObserveFrame obs = new();
            Vector2 At(int i, float t) => new(70, 74 + 4 * i);
            Play(world, 1, At, null, obs);
            foreach (Agent a in world.Agents)
                (a.Objectives.Role, a.Objectives.Site, a.Objectives.PushCueUntil) = (Role.Attacker, 0, 0);
            EventBatch blast = new() { Count = 1 };
            blast.Events[0] = new EventRecord { Kind = EventKind.Explosion, A = 1, C = (uint)item, X = 98, Y = 80, Value = 8f };
            world.OnEvents(blast);
            HashSet<int> went = [];
            Play(world, 5, At, _ => went.UnionWith(world.Agents.Where(a => a.Objectives.PushCueUntil > world.Now).Select(a => a.Slot)), obs);
            alone += went.Count < 2 ? 1 : 0;
            drafted += (int)world.Stats.PushTogethers;
        }
        return (alone, drafted);
    }

    [Fact]
    public void A_grenade_at_an_objective_is_followed_by_more_than_one_and_a_rocket_drafts_nobody()
    {
        (int aloneBefore, int none) = AfterABlast(FragItem, together: 0);
        (int alone, int drafted) = AfterABlast(FragItem, together: 2);
        Assert.Equal(0, none);
        Assert.True(drafted > 0 && alone < aloneBefore, $"alone or nobody {aloneBefore} -> {alone} of 24, {drafted} drafted");
        Assert.Equal(0, AfterABlast(RocketItem, together: 2).Drafted);
    }

    /// <summary>A medic 14 m from a downed teammate, an enemy in the open 32 m past them: over many medics, how many get there, and smoke on the way.</summary>
    private static (int Revived, int Smokes) Rescues(bool sure)
    {
        int revived = 0, smokes = 0;
        for (ulong seed = 1; seed <= 16; seed++)
        {
            string file = Path.Combine(Path.GetTempPath(), $"bb-rescue-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
            File.WriteAllText(file, """
                { "regen": false, "downed": { "bleed_s": 25 },
                  "items": [ { "id": 1, "class": "rifle" },
                    { "id": 11, "use": "ally", "effects": ["heal", "revive"], "cooldown_s": 7, "use_s": 1, "effect_s": 8, "heal_share": 1, "reach_m": 2 },
                    { "id": 13, "class": "thrown", "use": "throw", "effects": ["smoke"], "count": 2, "fuse_s": 2, "throw_ms": 20, "loft_deg": 10, "area_m": 8, "effect_s": 30 } ],
                  "loadouts": [ { "label": "medic", "items": [1, 11, 13] } ] }
                """);
            Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Gear = new SandboxGear(file) };
            File.Delete(file);
            SimPlayer medic = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 30), yaw: 0), hurt = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(24, 30), yaw: 0);
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(56, 30));
            TuningProfile tuning = new();
            tuning.Gear.SureRescues = sure;
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetGoals(sim.BuildObjectives());
            sim.OfferFirstLoadouts();
            foreach (ChoiceMessage choice in sim.PendingChoices)
                if (world.OnChoice(choice) is { } reply)
                    sim.ApplyChoice(reply);
            sim.PendingChoices.Clear();
            sim.EquipStanding();
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            for (int t = 0; t < 14 * 30; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                if (t == 10)
                    (hurt.Alive, hurt.Downed, hurt.Health, hurt.BleedAt) = (false, true, 0, t / 30f + 25f);
                world.Tick(observe, act);
                sim.ApplyAct(act);
            }
            revived += (int)Math.Min(1, world.Stats.Revives);
            smokes += (int)world.Stats.RescueSmokes;
            world.Close();
        }
        return (revived, smokes);
    }

    [Fact]
    public void A_downed_teammate_close_by_is_got_up_more_often_and_sometimes_behind_smoke()
    {
        (int before, int none) = Rescues(sure: false);
        (int after, int smokes) = Rescues(sure: true);
        Assert.Equal(0, none);
        Assert.True(after > before && smokes > 0, $"got up {before} -> {after} of 16, {smokes} smokes");
        TestContext.Current.SendDiagnosticMessage($"got up {before} -> {after} of 16, {smokes} smokes");
    }
}
