using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>shot at by someone it can see, a bot that is not losing shoots back first.</summary>
public sealed class CoverChoiceTests
{
    /// <summary>
    /// The peek fixture (BrainTests.A_pinned_bot_peeks_out_shoots_back_and_ducks):
    /// a long wall north of the bot, cover a few steps round its end, the
    /// shooter, here 23 m west, keeping up fire just past the bot's shoulder
    /// once the bot has it in view. The bot starts facing it, unhurt.
    /// </summary>
    [Fact]
    public void An_unhurt_bot_that_sees_its_shooter_answers_unless_its_nerve_is_low()
    {
        const int size = 120;
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
        for (int y = 85; y <= 100; y++)
            blocked[y * size + 72] = 1;
        Vector2 botAt = new(70, 82), shooterAt = new(48, 88);
        List<MapPoint> points = [new(MapPointKind.Spawn, 0, 0, botAt, 1), new(MapPointKind.Spawn, 1, 1, shooterAt, 1)];
        GridMap map = new("cover", size, size, 1f, blocked, points);
        int sawIt = 0, steadyCovered = 0, shaky = 0, shakyCovered = 0;
        List<string> notes = [];
        // 2026-11-29 (K3): 80 seeds, not 40. The guard below (20 bots that saw the shooter) is the same; a
        // rookie notices later by design, so only 18 of the first 40 saw it before the 14 s ended.
        for (ulong seed = 1; seed <= 80; seed++)
        {
            Simulation sim = new(map, seed);
            float yaw = MathF.Atan2(shooterAt.Y - botAt.Y, shooterAt.X - botAt.X);
            sim.AddPlayer(PlayerKind.Bot, 0, botAt, yaw: yaw);
            sim.AddPlayer(PlayerKind.Dummy, 1, shooterAt);
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetGoals(sim.BuildObjectives());
            SimPlayer bot = sim.Players[0], shooter = sim.Players[1];
            Agent agent = world.Agents.First();
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            bool covered = false, seen = false, brokeWithShot = false;
            for (int t = 0; t < 14 * Simulation.TickHz; t++)
            {
                bot.Health = 100; // unhurt throughout: the fire is only near misses
                shooter.Health = 100;
                sim.Step();
                // The shooter holds its ground in the open, swaying a step either way (easier to notice).
                shooter.Position = shooterAt + new Vector2(0, 1.5f * MathF.Sin(t * 2f / Simulation.TickHz));
                shooter.Velocity = new Vector2(0, 3f * MathF.Cos(t * 2f / Simulation.TickHz));
                Vector2 past = bot.Position + new Vector2(0, 1f);
                shooter.Yaw = MathF.Atan2(past.Y - shooter.Position.Y, past.X - shooter.Position.X);
                shooter.Pitch = 0;
                // The fire starts once the bot has the shooter in view, and keeps up.
                if (!seen && agent.Perception.Tracks.Any(k => k.State == TrackState.Visible && k.Entity == shooter.Id))
                    seen = true;
                if (seen && t % 8 == 3)
                    sim.Events.Add(new EventRecord { Kind = EventKind.Shot, A = shooter.Id, X = shooter.Position.X, Y = shooter.Position.Y, Z = shooter.Z + Simulation.Eye });
                // In view as the shot came, not only after: with the shooter just out of sight, cover is a fair answer.
                bool inView = agent.Perception.Tracks.Any(k => k.State == TrackState.Visible && k.Entity == shooter.Id);
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);
                // Broke for cover at this moment, with the shooter in view and rounds in the gun?
                if (agent.Combat.HasCover && !covered && agent.Ammo > 5 && inView
                    && agent.Perception.Tracks.Any(k => k.State == TrackState.Visible && k.Entity == shooter.Id))
                    brokeWithShot = true;
                covered |= agent.Combat.HasCover;
            }
            if (!seen)
                continue;
            sawIt++;
            bool lowNerve = agent.P.Nerve < 0.4f;
            if (lowNerve)
            {
                shaky++;
                shakyCovered += brokeWithShot ? 1 : 0;
            }
            else if (brokeWithShot)
            {
                steadyCovered++;
                notes.Add($"seed {seed} nerve {agent.P.Nerve:F2}");
            }
        }
        string text = $"{sawIt} of 80 saw the shooter before the fire began; {shaky} low-nerve ({shakyCovered} broke for cover with a shot); steady ones that did: {steadyCovered} ({string.Join(", ", notes)})";
        Assert.True(sawIt >= 20, text);
        // Steady, unhurt and one on one, the shooter in view and rounds in the
        // gun: it shoots back, it does not run. (It may still go once the
        // magazine is empty or the shooter drops out of sight.)
        Assert.True(steadyCovered == 0, text);
    }
}
