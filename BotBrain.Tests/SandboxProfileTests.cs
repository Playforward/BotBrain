using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>The sandbox's game profiles (--profile): a game's bodies, guns and pace.</summary>
public sealed class SandboxProfileTests
{
    // Two bodies, a long gun and a ten-pellet shotgun; the numbers are made up for the tests.
    private const string Profile = """
        { "game": "test", "note": "made up",
          "move": { "walk_ms": 3.0, "sprint_ms": 4.5, "crouch_ms": 1.5 },
          "respawn_s": 2, "regen": { "delay_s": 7, "per_s": 2 },
          "bodies": [ { "label": "big", "health": 280, "speed": 0.9 }, { "label": "small", "health": 100, "speed": 1.2 } ],
          "guns": [
            { "label": "rifle", "item": { "id": 1, "class": "rifle", "fire": "auto", "mag": 25, "reload_s": 2, "rounds_per_s": 8, "range_m": [5, 50] },
              "damage": 35, "head": 1.5, "full_damage_m": 25, "half_damage_m": 25, "cone_deg": [0.25, 3] },
            { "label": "shotgun", "item": { "id": 2, "class": "shotgun", "fire": "semi", "mag": 6, "reload_s": 3, "rounds_per_s": 1, "range_m": [0, 20] },
              "damage": 20, "head": 1.3, "pellets": 10, "full_damage_m": 7, "half_damage_m": 15, "cone_deg": [4, 5] } ] }
        """;

    private static SandboxProfile Load(string json = Profile)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-profile-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, json);
        SandboxProfile profile = new(file);
        File.Delete(file);
        return profile;
    }

    [Fact]
    public void Damage_is_full_to_the_full_damage_distance_then_halves_down_to_a_quarter()
    {
        SandboxProfile.GunSpec gun = Load().File.Guns[0];
        Assert.Equal(35f, SandboxProfile.DamageAt(gun, 10f));
        Assert.Equal(35f, SandboxProfile.DamageAt(gun, 25f));
        Assert.Equal(17.5f, SandboxProfile.DamageAt(gun, 50f), 3);
        Assert.Equal(35f * 0.25f, SandboxProfile.DamageAt(gun, 140f), 3);
    }

    /// <summary>
    /// A player spawns with its body's health and moves at its body's share of the
    /// profile's speed; the brain is told the profile's guns and each player's gun.
    /// </summary>
    [Fact]
    public void Players_take_their_bodys_health_and_speed_and_report_the_gun_they_hold()
    {
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Profile = Load() };
        Manifest manifest = sim.BuildManifest();
        Assert.Equal([1, 2], manifest.Items.Select(i => i.Id));
        Assert.Equal(3.0f, manifest.ControlModes["foot_shooter"].Move.WalkMS);

        // Bots (no brain here): their sticks stay where the test puts them, as a dummy's would not.
        List<SimPlayer> players = [.. Enumerable.Range(0, 20).Select(i => sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10 + 2 * i, 30), 0))];
        Assert.Contains(players, p => p.Body == 0);
        Assert.Contains(players, p => p.Body == 1);
        foreach (SimPlayer p in players)
        {
            Assert.Equal(sim.Profile!.File.Bodies[p.Body].Health, p.Health);
            Assert.Equal(sim.Profile.File.Guns[p.Gun].Item.Mag, p.Ammo);
        }

        ObserveFrame observe = new();
        sim.FillObserve(observe);
        for (int i = 0; i < observe.EntityCount; i++)
        {
            SimPlayer p = players.First(q => q.Id == observe.Entities[i].Id);
            Assert.Equal(sim.Profile!.File.Guns[p.Gun].Item.Id, observe.Entities[i].HeldItem);
            Assert.Equal(254, observe.Entities[i].Health); // full health, whatever the body's
        }

        // Full stick forward for a second: each body at its own speed.
        for (int t = 0; t < Simulation.TickHz; t++)
        {
            foreach (SimPlayer p in players)
                p.MoveY = 1;
            sim.Step();
        }
        float Speed(int body) => players.Where(p => p.Body == body).Average(p => p.Velocity.Length());
        Assert.Equal(3.0f * 0.9f, Speed(0), 1);
        Assert.Equal(3.0f * 1.2f, Speed(1), 1);
    }

    /// <summary>
    /// A shotgun's pellets each go their own way, and what one round does to one
    /// player is dealt at once: point blank into a small body, one round kills,
    /// with one death event, not ten.
    /// </summary>
    [Fact]
    public void A_shotgun_round_point_blank_kills_a_small_body_once()
    {
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Profile = Load() };
        SimPlayer shooter = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(20, 30), 0);
        SimPlayer target = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(22, 30), MathF.PI);
        shooter.Loadout = 1;
        target.Body = 1;
        target.MaxHealth = target.Health = 100;
        shooter.Gun = 1;
        shooter.Ammo = 6;
        shooter.Held = Simulation.BitFire;
        sim.Step();
        Assert.False(target.Alive);
        Assert.Equal(1, sim.Events.Count(e => e.Kind == EventKind.Death && e.A == target.Id));
        Assert.Equal(5, shooter.Ammo);
        Assert.Equal(1, sim.Profile!.GunKills[1]);
    }

    /// <summary>The brain is offered every gun as a loadout at each spawn and picks one; the bot carries it.</summary>
    [Fact]
    public void The_brain_picks_each_bots_gun_from_the_profile()
    {
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Profile = Load() };
        for (int i = 0; i < 6; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetObjectives(sim.BuildObjectives());
        sim.OfferFirstLoadouts();
        Assert.Equal(6, sim.PendingChoices.Count);
        Assert.All(sim.PendingChoices, c => Assert.Equal([[1], [2]], c.Options.Select(o => o.Items)));
        foreach (ChoiceMessage choice in sim.PendingChoices)
            if (world.OnChoice(choice) is { } reply)
                sim.ApplyChoice(reply);
        sim.PendingChoices.Clear();
        sim.EquipStanding();
        Assert.Equal(6, sim.Profile!.ChoicesAnswered);
        foreach (SimPlayer bot in sim.Players)
            Assert.Equal(bot.Loadout, bot.Gun);
    }

    /// <summary>With respawn waves a player is in the frame before it was ever dressed: nothing in hand, not a crash (2026-12-23).</summary>
    [Fact]
    public void Somebody_waiting_for_the_first_wave_holds_nothing()
    {
        Simulation sim = new(MapGenerator.Generate(5, 64, buildings: false), 5) { Profile = Load() };
        SimPlayer waiting = sim.AddPlayer(PlayerKind.Bot, 0);
        waiting.Gun = -1;
        ObserveFrame frame = new();
        sim.FillObserve(frame);
        Assert.Equal(0, frame.Entities[0].HeldItem);
    }
}
