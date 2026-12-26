using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Being shot at, near and far (PerceptionSystem.UnderFire.cs).</summary>
public sealed class UnderFireTests
{
    private const int Hz = Simulation.TickHz;

    /// <summary>A long open floor, with a wall to hide behind near the bot when asked for.</summary>
    private static GridMap Field(bool wall)
    {
        const int w = 260, h = 60;
        byte[] blocked = new byte[w * h];
        for (int x = 0; x < w; x++)
            blocked[x] = blocked[(h - 1) * w + x] = 1;
        for (int y = 0; y < h; y++)
            blocked[y * w] = blocked[y * w + w - 1] = 1;
        if (wall)
            for (int y = 32; y < 40; y++)
                blocked[y * w + 32] = 1;
        return new GridMap("field", w, h, 1f, blocked, [new(MapPointKind.Spawn, 0, 0, new Vector2(10, 30), 2), new(MapPointKind.Spawn, 1, 1, new Vector2(250, 30), 2)]);
    }

    private static World Run(Simulation sim, bool on, float seconds, Action<int, World, EventBatch> each)
    {
        TuningProfile tuning = new();
        tuning.Perception.UnderFire = on;
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < seconds * Hz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            each(t, world, events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        return world;
    }

    private static void Hit(EventBatch events, SimPlayer victim, SimPlayer shooter)
    {
        Vector2 way = Vector2.Normalize(shooter.Position - victim.Position);
        events.Add(new EventRecord { Kind = EventKind.Damage, A = victim.Id, B = shooter.Id, X = way.X, Y = way.Y, Value = 5 });
    }

    private static bool Sees(World w, uint id) => w.Agents[0].Perception.Tracks.Any(k => k.State == TrackState.Visible && k.Entity == id);

    /// <summary>Seconds until a still enemy 12 m off and to one side is made out, averaged over seeds (the run's length when never).</summary>
    private static float NoticeTime(bool on, bool hit)
    {
        float total = 0;
        const int runs = 10;
        for (ulong seed = 1; seed <= runs; seed++)
        {
            Simulation sim = new(Field(false), seed);
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 30), yaw: 0);
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, bot.Position);
            float seen = 4;
            Run(sim, on, 4, (t, w, events) =>
            {
                // Kept beside where it looks, so what is timed is the noticing and not the turning.
                enemy.Position = bot.Position + 12f * new Vector2(MathF.Cos(bot.Yaw + 0.5f), MathF.Sin(bot.Yaw + 0.5f));
                enemy.Velocity = default;
                enemy.Health = bot.Health = 100;
                if (hit && t == 2)
                    Hit(events, bot, enemy);
                if (seen >= 4 && Sees(w, enemy.Id))
                    seen = t / (float)Hz;
            });
            total += seen;
        }
        return total / runs;
    }

    [Fact]
    public void Someone_near_is_made_out_sooner_and_sooner_still_once_they_have_hit_it()
    {
        float before = NoticeTime(on: false, hit: false), now = NoticeTime(on: true, hit: false), hit = NoticeTime(on: true, hit: true);
        Assert.True(now < 0.75f * before, $"still, 12 m, to one side: {now:F2} s, before {before:F2} s");
        Assert.True(hit < now, $"after a hit {hit:F2} s, without {now:F2} s");
        Assert.True(now > 0.15f, $"still a person's eyes: {now:F2} s");
    }

    /// <summary>
    /// Shot in the back from near or far, a bot takes the time a person does to come round: nothing in the first tenth of a second,
    /// no faster than its stick turns after that, and a while before it faces whoever it was.
    /// </summary>
    [Theory]
    [InlineData(8f)]
    [InlineData(25f)]
    [InlineData(60f)]
    public void Shot_in_the_back_it_does_not_snap_round(float distance)
    {
        const int At = 30;
        float soonest = 9, most = 0;
        for (ulong seed = 1; seed <= 12; seed++)
        {
            Simulation sim = new(Field(false), seed);
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(120, 30), yaw: 0);
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, bot.Position);
            float yawAt = 0, before = 0, round = 9;
            World world = Run(sim, true, 4, (t, w, events) =>
            {
                bot.Health = enemy.Health = 100;
                enemy.Velocity = default;
                if (t <= At) // straight behind it, however it looks
                    enemy.Position = bot.Position - distance * new Vector2(MathF.Cos(bot.Yaw), MathF.Sin(bot.Yaw));
                if (t == At)
                {
                    yawAt = before = bot.Yaw;
                    Hit(events, bot, enemy);
                    return;
                }
                if (t < At)
                    return;
                most = MathF.Max(most, MathF.Abs(MathF.IEEERemainder(bot.Yaw - before, MathF.Tau)) * Hz * 180 / MathF.PI);
                before = bot.Yaw;
                float s = (t - At) / (float)Hz;
                Vector2 to = enemy.Position - bot.Position;
                float turned = MathF.Abs(MathF.IEEERemainder(bot.Yaw - yawAt, MathF.Tau)), off = MathF.Abs(MathF.IEEERemainder(MathF.Atan2(to.Y, to.X) - bot.Yaw, MathF.Tau));
                if (s <= 0.1f)
                    Assert.True(turned < 0.35f, $"seed {seed}: {turned * 180 / MathF.PI:F0} degrees round {s:F2} s after the hit");
                if (round > 8 && off < 30 * MathF.PI / 180)
                    round = s;
            });
            Assert.Equal(0, world.Stats.Faults);
            soonest = MathF.Min(soonest, round);
        }
        Assert.True(soonest > 0.3f, $"one faced it {soonest:F2} s after the hit");
        Assert.True(most <= new LookSpec().MaxTurnDegS + 1, $"{most:F0} degrees a second");
    }

    [Fact]
    public void A_shooter_past_the_view_range_is_found_or_hidden_from()
    {
        int found = 0, before = 0, hid = 0;
        for (ulong seed = 1; seed <= 8; seed++)
            foreach (bool on in new[] { true, false })
            {
                Simulation sim = new(Field(true), seed);
                SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(30, 34), yaw: MathF.PI);
                SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(190, 28));
                bool seen = false, cover = false;
                World world = Run(sim, on, 8, (t, w, events) =>
                {
                    bot.Health = enemy.Health = 100;
                    enemy.Position = new Vector2(190, 28);
                    enemy.Velocity = default;
                    if (t % Hz == 5 && t < 5 * Hz)
                        Hit(events, bot, enemy);
                    seen |= Sees(w, enemy.Id);
                    cover |= w.Agents[0].Combat.HasCover;
                });
                if (on)
                {
                    found += seen ? 1 : 0;
                    hid += cover ? 1 : 0;
                }
                else
                    before += seen ? 1 : 0;
            }
        Assert.Equal(0, before);
        Assert.True(found + hid >= 6, $"found the shooter in {found} of 8, got out of the line in {hid}");
    }
}
