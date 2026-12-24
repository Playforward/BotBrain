using System.Numerics;
using BotBrain.Core;
using BotBrain.Core.Loadouts;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Challenge grinders chase the game's own awards (2026-12-15).</summary>
public sealed class ChallengeTests
{
    private static World Run(Simulation sim, int ticks, Action<World>? first = null)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 1 });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(new GoalsMessage());
        first?.Invoke(world);
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        return world;
    }

    private static ChallengeSpec Medal(string id, string kind, long progress, long target, string? tag = null) =>
        new() { Id = id, Kind = kind, Tag = tag, Career = true, Progress = progress, Target = target };

    /// <summary>
    /// The pick: a medal nearly done is chased far more than one barely
    /// started; one already won, or one play cannot aim at, never.
    /// </summary>
    [Fact]
    public void A_grinder_chases_the_award_nearest_done_and_never_one_won()
    {
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 1);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 10), yaw: 0);
        World world = Run(sim, 1);
        Agent a = world.Agents[0];
        List<ChallengeSpec> list =
        [
            Medal("pistol_medal", ChallengeKinds.KillsWith, 230, 250, "sidearm"),
            Medal("sniper_medal", ChallengeKinds.KillsWith, 10, 1000, "sniper"),
            Medal("won_medal", ChallengeKinds.Heals, 10000, 10000),
            Medal("unknown", "wins_as_attacker", 0, 100),
        ];
        Dictionary<string, int> picks = [];
        for (int i = 0; i < 400; i++)
        {
            a.Wants.GrindAward = null;
            world.Mind.ChooseChallenge(a, list);
            if (a.Wants.GrindAward is { } id)
                picks[id] = picks.GetValueOrDefault(id) + 1;
        }
        Assert.True(picks.GetValueOrDefault("pistol_medal") > 4 * picks.GetValueOrDefault("sniper_medal"),
            string.Join(", ", picks.Select(p => $"{p.Key} {p.Value}")));
        Assert.False(picks.ContainsKey("won_medal"));
        Assert.False(picks.ContainsKey("unknown"));
        world.Mind.ChooseChallenge(a, [Medal("pistol_medal", ChallengeKinds.KillsWith, 230, 250, "sidearm")]);
        Assert.Equal(GrindFocus.Weapon, a.Wants.Grind);
        Assert.Equal("sidearm", a.Wants.GrindTag);
    }

    /// <summary>Grinding sidearm kills: the pistol comes out between fights and stays out.</summary>
    [Fact]
    public void A_sidearm_grinder_draws_the_pistol_and_keeps_it()
    {
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 1) { ExtendedVerbs = true };
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 10), yaw: 0);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 20), yaw: 0);
        World world = Run(sim, 10 * Simulation.TickHz, w =>
        {
            Agent grinder = w.Agents[0];
            grinder.Wants.Agenda = MatchAgenda.ChallengeGrinder;
            w.Mind.ChooseChallenge(grinder, [Medal("pistol_medal", ChallengeKinds.KillsWith, 0, 250, "sidearm")]);
        });
        Assert.True(world.Agents[0].Combat.UsingSidearm, "the grinder never drew its pistol");
        Assert.False(world.Agents[1].Combat.UsingSidearm, "the other bot drew its pistol for no reason");
    }

    /// <summary>The opening slot follows the weapon grind: the slot with a sidearm for a sidearm grind.</summary>
    [Fact]
    public void A_weapon_grind_opens_on_the_slot_carrying_that_weapon()
    {
        LoadoutCatalog catalog = new(SandboxLoadouts.Pool34());
        Persona p = Persona.Generate(5);
        LoadoutTuning always = new() { GrindSlotChance = 1f };
        static CustomLoadoutSpec L(int index, params string[] items) => new() { Index = index, Slots = { ["primary"] = [.. items] } };
        List<CustomLoadoutSpec> slots = [L(0, "rifle_starter"), L(1, "rifle_starter", "pistol"), L(2, "rifle_starter")];
        Assert.Equal(1, LoadoutMind.GrindSlot(catalog, slots, GrindFocus.Weapon, p, 3, always, "sidearm"));
        Assert.Equal(0, LoadoutMind.GrindSlot(catalog, slots, GrindFocus.Weapon, p, 3, always, "sniper"));
    }

    /// <summary>
    /// Map familiarity comes from the game (2026-12-15): the matches its soldier has
    /// played on this map, by map id. Many there, it knows the map better than with none; a count
    /// for another map does not count here.
    /// </summary>
    [Fact]
    public void Map_familiarity_follows_the_games_count_for_this_map()
    {
        Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 1);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 10), yaw: 0);
        World world = Run(sim, 1);
        Agent a = world.Agents[0];
        string here = sim.Map.Id;

        world.OnLoadoutState(new LoadoutStateMessage { Slot = a.Slot, MapMatches = new() { ["some_other_map"] = 500 } });
        Assert.Null(a.Tonight.MapMatches);
        world.OnLoadoutState(new LoadoutStateMessage { Slot = a.Slot, MapMatches = new() { [here] = 0 } });
        Assert.Equal(0, a.Tonight.MapMatches);
        float fresh = a.Tonight.Familiarity;
        world.OnLoadoutState(new LoadoutStateMessage { Slot = a.Slot, MapMatches = new() { [here] = 200 } });
        Assert.Equal(200, a.Tonight.MapMatches);
        Assert.True(a.Tonight.Familiarity > fresh + 0.3f, $"200 matches here: {a.Tonight.Familiarity:F2}, none: {fresh:F2}");
    }
}
