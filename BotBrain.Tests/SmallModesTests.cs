using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Quick matches with one thing to win by: kills (ShooterModule.Race.cs), a zone (ShooterModule.ZonePlans.cs), a thing carried on foot (ShooterModule.HandCarry.cs), and small maps (WorldContext.Rulers.cs).</summary>
public sealed class SmallModesTests
{
    private const float MapM = 128;

    private static (Simulation Sim, World World) Match(SmallMode mode, ulong seed = 5, TuningProfile? tuning = null, int bots = 12, float target = 1000, float limit = 600)
    {
        Simulation sim = new(MapGenerator.Generate(seed, (int)MapM, buildings: false), seed) { ExtendedVerbs = true };
        sim.SetMode(mode, target, limit);
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        return (sim, world);
    }

    private static void Play(Simulation sim, World world, float seconds, Action? each = null)
    {
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < seconds * Simulation.TickHz && !sim.Over; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            each?.Invoke();
        }
    }

    private static void Say(World world, params (byte Team, float Score)[] scores)
    {
        EventBatch batch = new();
        foreach ((byte team, float score) in scores)
            batch.Add(new EventRecord { Kind = EventKind.Score, A = team, Value = score });
        world.OnEvents(batch);
    }

    [Fact]
    public void In_a_kill_race_those_who_came_to_win_have_something_to_do()
    {
        (_, World race) = Match(SmallMode.Race);
        (_, World plain) = Match(SmallMode.Race, tuning: new TuningProfile { Race = new RaceTuning { Enabled = false } });
        Assert.True(race.Ctx.KillRace);
        Assert.False(plain.Ctx.KillRace);
        float[] w = new float[WorldContext.PlanKinds];
        foreach (MatchAgenda agenda in new[] { MatchAgenda.PlayToWin, MatchAgenda.Strategist, MatchAgenda.Watchdog })
        {
            race.Agents[0].Wants.Agenda = plain.Agents[0].Wants.Agenda = agenda;
            race.Mind.PlanWants(race.Agents[0], w);
            Assert.True(w[(int)PlanKind.HoldArea] > 0 && w[(int)PlanKind.Prowl] > 0, $"{agenda} wants nothing of a kill race");
            Assert.True(w[(int)PlanKind.Take] == 0 && w[(int)PlanKind.Patrol] == 0, $"{agenda} looks for an objective that is not there");
            plain.Mind.PlanWants(plain.Agents[0], w);
            Assert.Equal(0, w[(int)PlanKind.HoldArea]);
        }
    }

    [Fact]
    public void The_scoreboard_turns_a_side_to_holding_or_to_hunting()
    {
        (Simulation sim, World world) = Match(SmallMode.Race, target: 50);
        Play(sim, world, 1.5f);
        Assert.Equal(RacePosture.Level, world.Mind.PostureOf(0));

        Say(world, (0, 9), (1, 1)); // a lead, but the match is young
        Play(sim, world, 0);
        world.Shooter.UpdateRaceForTest();
        Assert.Equal(RacePosture.Level, world.Mind.PostureOf(0));

        Say(world, (0, 30), (1, 20));
        world.Shooter.UpdateRaceForTest();
        Assert.Equal((RacePosture.Ahead, RacePosture.Behind), (world.Mind.PostureOf(0), world.Mind.PostureOf(1)));

        float Want(int team, PlanKind kind)
        {
            Agent a = world.Agents.First(x => x.Team == team);
            a.Wants.Agenda = MatchAgenda.PlayToWin;
            a.Char = new Character(.5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f, .5f);
            a.Plan.Last = PlanKind.None;
            float[] w = new float[WorldContext.PlanKinds];
            world.Mind.PlanWants(a, w);
            return w[(int)kind] / w.Sum();
        }
        Assert.True(Want(0, PlanKind.HoldArea) > Want(1, PlanKind.HoldArea));
        Assert.True(Want(1, PlanKind.Prowl) > Want(0, PlanKind.Prowl));

        Say(world, (0, 30), (1, 29));
        world.Shooter.UpdateRaceForTest();
        Assert.Equal((RacePosture.Level, RacePosture.Level), (world.Mind.PostureOf(0), world.Mind.PostureOf(1)));
    }

    [Fact]
    public void A_body_that_only_names_the_race_in_its_manifest_is_played_as_before()
    {
        (Simulation sim, World world) = Match(SmallMode.None);
        Assert.Contains(GoalKinds.ScoreRace, sim.BuildManifest().GoalKinds);
        Assert.False(world.Ctx.KillRace);
        Play(sim, world, 20);
        Assert.Equal(0, world.Stats.RacePostures.Sum());
    }

    [Fact]
    public void A_big_map_keeps_its_distances_and_a_small_one_shrinks_them()
    {
        static float ScaleOf(float metres, float reference = 230)
        {
            List<MapPoint> corners = [.. new Vector2[] { new(10, 10), new(10 + metres, 10), new(10, 12), new(12, 10) }
                .Select((p, i) => new MapPoint(MapPointKind.Interest, 255, i, p, 2))];
            GridMap map = new("scale", 200, 200, 2f, new byte[200 * 200], corners);
            Manifest manifest = new() { Title = "test", Build = "1", TickHz = 30, Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } }, Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] } };
            manifest.SetControl(new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire"], Look = new LookSpec(), Move = new MoveSpec() });
            return new World(1, manifest, map, new BrainOptions { Tuning = new TuningProfile { Pace = new PaceTuning { MapReferenceM = reference } } }).Ctx.MapScale;
        }
        Assert.Equal(1f, ScaleOf(237)); // the smallest level the distances were set on
        Assert.Equal(1f, ScaleOf(380));
        Assert.InRange(ScaleOf(138), 0.55f, 0.65f);
        Assert.Equal(1f, ScaleOf(138, reference: 0)); // turned off
    }

    [Fact]
    public void Somebody_stands_in_the_zone_while_others_keep_the_ground_round_it()
    {
        // Some matches are a stand-off no side breaks in 90 s (2 or 3 seeds in 12, whatever the rulers): judged together.
        const int matches = 8;
        int captured = 0, outside = 0, inside = 0, held = 0;
        for (ulong seed = 257; seed < 257 + matches; seed++)
        {
            (Simulation sim, World world) = Match(SmallMode.Zone, seed);
            Play(sim, world, 90, () =>
            {
                foreach (Agent a in world.Agents)
                    if (a.Alive && world.Shooter.PlanAway(a))
                        outside++;
                    else if (a.Alive)
                        inside++;
            });
            captured += sim.Zones.Sum(z => z.Captures);
            held += (int)sim.Score.Sum();
        }
        Assert.True(held > 25 * matches, $"the zone was held {held / matches} s of 90 on average");
        Assert.True(captured >= matches / 2, $"{captured} captures");
        Assert.True(outside > 0.05 * (outside + inside), "nobody ever left the circle");
        Assert.True(outside < 0.6 * (outside + inside), "too many away from the zone");
    }

    [Fact]
    public void A_thing_in_the_middle_is_fetched_and_brought_home()
    {
        // Judged over many matches: one alone has anything from none to six, and with six of them one draw in six
        // missed the bars whatever the brain (800 seeds, 2026-12-23). The bars are what they were, a match.
        const int matches = 48;
        int picked = 0, brought = 0;
        Parallel.For(1, matches + 1, new ParallelOptions { MaxDegreeOfParallelism = 4 }, seed =>
        {
            (Simulation sim, World world) = Match(SmallMode.Carry, (ulong)seed);
            Play(sim, world, 120);
            Interlocked.Add(ref picked, sim.Pickups);
            Interlocked.Add(ref brought, sim.Brought);
        });
        Assert.True(picked >= matches * 8 / 6, $"picked up {picked} times");
        Assert.True(brought >= matches * 4 / 6, $"brought in {brought} times of {picked}");
    }

    [Fact]
    public void Turned_off_nobody_carries()
    {
        (Simulation sim, World world) = Match(SmallMode.Carry, tuning: new TuningProfile { HandCarry = new HandCarryTuning { Enabled = false } });
        Play(sim, world, 30);
        Assert.Equal(0, world.Stats.CarryStarts);
    }
}
