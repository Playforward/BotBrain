using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;
using Xunit;

namespace BotBrain.Tests;

/// <summary>K3/N4 (2026-11-29): skill reaches decisions; the minimap.</summary>
public sealed class DecisionSkillTests
{
    [Fact]
    public void Decision_skill_skews_to_the_rookie_end_and_rises_with_skill()
    {
        List<Persona> all = [.. Enumerable.Range(0, 3000).Select(i => Persona.Generate((ulong)i * 7919UL + 17))];
        float[] savvy = [.. all.Select(p => p.Savvy).OrderBy(x => x)];
        float median = savvy[savvy.Length / 2], p90 = savvy[(int)(0.9 * savvy.Length)];
        Assert.InRange(median, 0.05f, 0.30f); // the median player was tactically poor
        Assert.InRange(p90, 0.55f, 0.95f);    // the veterans are the exception, not absent
        float low = all.Where(p => p.Skill < -1).Average(p => p.Savvy), high = all.Where(p => p.Skill > 1).Average(p => p.Savvy);
        Assert.True(high > low + 0.4f, $"rookies {low:F2}, veterans {high:F2}");
        Assert.All(all, p => Assert.InRange(p.TrackSlots, 2, 4));
        Assert.True(all.Where(p => p.Savvy > 0.8f).Average(p => p.MistakeRate) < 0.25f * all.Where(p => p.Savvy < 0.1f).Average(p => p.MistakeRate));
        Assert.True(all.Average(p => p.Savvy) < 0.45f);
    }

    /// <summary>An enemy firing within the minimap's reach of a living teammate becomes brief known fire for that team, and not for the shooter's own.</summary>
    [Fact]
    public void An_enemy_firing_near_a_teammate_is_reported_to_the_minimap()
    {
        Simulation sim = new(MapGenerator.Generate(3, 160, buildings: false), 5);
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(70, 80), yaw: 0);
        SimPlayer shooter = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(20, 80));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < 3 * Simulation.TickHz; t++)
        {
            sim.Step();
            if (t % 10 == 5)
                sim.Events.Add(new EventRecord { Kind = EventKind.Shot, A = shooter.Id, X = shooter.Position.X, Y = shooter.Position.Y, Z = shooter.Z + Simulation.Eye });
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        // 50 m from the bot: inside the 65 m minimap. The bot's team knows the fire; the shooter's team does not.
        Assert.True(world.Shooter.FireHeatAt(0, new Vector2(20, 80)) > 0.05f, $"heat {world.Shooter.FireHeatAt(0, new Vector2(20, 80)):F2}");
        Assert.Equal(0f, world.Shooter.FireHeatAt(1, new Vector2(20, 80)));
    }
    /// <summary>
    /// 2026-11-29: veterans look after their health. Savvy 0 keeps
    /// the temperament-only habits exactly; a veteran tops up sooner, at the
    /// first lull, without fumbling, and almost never heals in the open.
    /// </summary>
    [Fact]
    public void Veterans_heal_sooner_and_more_carefully_than_rookies()
    {
        List<Persona> all = [.. Enumerable.Range(0, 2000).Select(i => Persona.Generate((ulong)i * 7919UL + 17))];
        foreach (Persona p in all.Take(200))
            Assert.Equal(GearHabits.Of(p), GearHabits.Of(p, 0f));
        GearHabits[] rookies = [.. all.Where(p => p.Savvy < 0.1f).Select(p => GearHabits.Of(p, p.Savvy))];
        GearHabits[] veterans = [.. all.Where(p => p.Savvy >= 0.45f).Select(p => GearHabits.Of(p, p.Savvy))];
        Assert.True(veterans.Average(h => h.HealAt) > rookies.Average(h => h.HealAt) + 0.12f);
        Assert.True(veterans.Average(h => h.SafeAfter) < 0.75f * rookies.Average(h => h.SafeAfter));
        Assert.True(veterans.Average(h => h.HealHesitation) < 0.75f * rookies.Average(h => h.HealHesitation));
        Assert.True(veterans.Average(h => h.OpenHealer) < 0.5f * rookies.Average(h => h.OpenHealer));
        Assert.True(veterans.Average(h => h.ForgetChance) < 0.6f * rookies.Average(h => h.ForgetChance));
    }
}
