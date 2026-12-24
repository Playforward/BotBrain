using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>How fast a game is played (PaceTuning.cs): a quick game's numbers make for quick bots, and small magazines do not hold anyone up.</summary>
public sealed class PaceTests
{
    private static TuningProfile Quick()
    {
        TuningProfile t = new();
        t.Pace = new PaceTuning
        {
            CarefulEnemyM = 9, CarefulContactM = 0, CarefulSuppression = 5, CloseInM = 7, OwnPaceMin = 0.9f, SprintLength = 1.6f,
            SprintRest = 0.5f, SprintPassUp = 0.25f, CornerMin = 0.85f, RunCorners = true, EyesAhead = true, Stops = 0.3f, Beats = 0.3f,
            TopUpShare = 0.45f, FightPaceMin = 0.8f, StrafeMin = 0.88f, ChaseFrom = 0.3f, Reaction = 0.6f, AimTime = 0.65f,
            TriggerEase = 1.7f, Herd = 0.25f, SpreadM = 18, FlankShared = true, FlankFromM = 14, Room = 1.4f, Overtakes = true,
            RunHopS = 7, FightHopS = 4,
        };
        return t;
    }

    private sealed record Played(float Speed, float Fast, int Jumps, int EarlyJumps, float Reloading, int Kills);

    /// <summary>Two teams of five on a small map, for a few seeds.</summary>
    private static Played Play(TuningProfile tuning, int magazine = Simulation.Magazine, float seconds = 40)
    {
        double metres = 0, alive = 0, fast = 0, reloading = 0;
        int jumps = 0, early = 0, kills = 0;
        for (ulong seed = 1; seed <= 3; seed++)
        {
            Simulation sim = new(MapGenerator.Generate(seed + 4, 120, buildings: true), seed) { ExtendedVerbs = true };
            for (int i = 0; i < 10; i++)
                sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2), new Vector2(i % 2 == 0 ? 12 + 2 * i : 100 - 2 * i, i % 2 == 0 ? 15 : 105));
            Manifest hello = sim.BuildManifest();
            foreach (KitEntrySpec item in hello.KitCatalog.Where(x => x.Class == "rifle"))
                item.Resource.Mag = magazine;
            World world = new(1, hello, sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed * 77, Tuning = tuning });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            ObserveFrame observe = new();
            ActFrame act = new();
            for (int t = 0; t < seconds * Simulation.TickHz; t++)
            {
                foreach (SimPlayer p in sim.Players)
                    p.Ammo = Math.Min(p.Ammo, magazine); // the simulation's own magazine is a rifle's
                Vector2[] was = [.. sim.Players.Select(p => p.Position)];
                sim.Step();
                sim.FillObserve(observe);
                world.Tick(observe, act);
                sim.ApplyAct(act);
                for (int i = 0; i < sim.Players.Count; i++)
                {
                    SimPlayer p = sim.Players[i];
                    float step = Vector2.Distance(p.Position, was[i]);
                    if (!p.Alive || step > 1)
                        continue;
                    alive++;
                    metres += step;
                    fast += step > 5f * Simulation.Dt ? 1 : 0;
                    reloading += (p.Held & Simulation.BitReload) != 0 && p.Ammo >= magazine ? 1 : 0;
                }
                if (t == 2 * Simulation.TickHz)
                    early += sim.Players.Sum(p => p.Jumps);
            }
            jumps += sim.Players.Sum(p => p.Jumps);
            kills += sim.Players.Sum(p => p.Kills);
        }
        return new((float)(metres / (alive * Simulation.Dt)), (float)(fast / alive), jumps, early, (float)(reloading / alive), kills);
    }

    /// <summary>The quick numbers: faster on their feet, on the run far more often, and jumping, but not all together at the start.</summary>
    [Fact]
    public void A_quick_game_has_quick_bots()
    {
        Played old = Play(new()), quick = Play(Quick());
        string text = $"as it was {old}; quick {quick}";
        Assert.True(quick.Speed > 1.04f * old.Speed, text);
        Assert.True(quick.Fast > 1.2f * old.Fast, text);
        Assert.True(quick.Jumps > old.Jumps + 10, text);
        Assert.True(quick.EarlyJumps <= 6, text); // 30 bots, their first two seconds
    }

    /// <summary>Live 2026-12-23: with a shotgun's six rounds the point to top up at was above a full magazine, and the reload was held for good.</summary>
    [Fact]
    public void A_full_small_magazine_is_not_reloaded()
    {
        Played six = Play(new(), magazine: 6, seconds: 25);
        Assert.True(six.Reloading < 0.02f, $"{six}");
    }

    /// <summary>What a tuning file does not say stays as it was.</summary>
    [Fact]
    public void The_defaults_change_nothing()
    {
        PaceTuning p = new();
        Assert.Equal((45f, 30f, 0f, 30f, 0.5f), (p.CarefulEnemyM, p.CarefulContactM, p.CarefulSuppression, p.CloseInM, p.OwnPaceMin));
        Assert.Equal((1f, 1f, 1f, 1f, 1f), (p.Reaction, p.AimTime, p.TriggerEase, p.Herd, p.Room));
        Assert.Equal((0f, 0f, 0f, 0f), (p.SpreadM, p.TopUpShare, p.RunHopS, p.FightHopS));
        Assert.Equal((false, false, false, false), (p.RunCorners, p.EyesAhead, p.FlankShared, p.Overtakes));
    }
}
