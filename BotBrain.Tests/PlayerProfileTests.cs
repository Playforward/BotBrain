using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>Who a player is, from twelve traits (V2-C): <see cref="PlayerProfile"/>, what it is there for, and the shooter's jobs on top.</summary>
public sealed class PlayerProfileTests
{
    private static ulong Seed(int i) => (ulong)i * 7919UL + 17;
    private static IEnumerable<Persona> People(int n) => Enumerable.Range(1, n).Select(i => Persona.Generate(Seed(i)));

    // ---- the twelve ----

    [Fact]
    public void Most_people_are_far_out_in_most_things()
    {
        float[][] all = [.. People(500).Select(p => p.Profile!.Core)];
        float ends = all.SelectMany(c => c).Average(x => x <= 0.25f || x >= 0.75f ? 1f : 0f);
        Assert.True(ends >= 0.55f, $"{ends:P0} of traits near an end");
        for (int t = 0; t < 11; t++) // and it is so of each: no trait is a bell curve under another name
        {
            Assert.InRange(all.Average(c => c[t] <= 0.25f || c[t] >= 0.75f ? 1f : 0f), 0.5f, 1f);
            Assert.InRange(all.Average(c => c[t]), 0.35f, 0.65f);
        }
    }

    [Fact]
    public void Nobody_is_a_contradiction()
    {
        int seen = 0;
        foreach (Persona p in People(1000))
        {
            PlayerProfile c = p.Profile!;
            Assert.All(c.Core, x => Assert.InRange(x, 0f, 1f));
            Assert.Equal(p.Skill, c.Skill);
            Assert.InRange(c.HudAttentionDelayS, 0.3f, 5f);
            switch (p.Archetype)
            {
                case PlayArchetype.Camper:
                    seen |= 1;
                    Assert.True(c.Aggression <= 0.60f && c.Closeness <= 0.45f && p.Cast != CastKind.Rusher, $"seed {p.Seed}: a camper {c}, {p.Cast}");
                    break;
                case PlayArchetype.Rusher:
                    seen |= 2;
                    Assert.True(c.Aggression >= 0.45f && c.Closeness >= 0.55f && p.Cast != CastKind.Holder, $"seed {p.Seed}: a rusher {c}, {p.Cast}");
                    break;
                case PlayArchetype.Medic:
                    seen |= 4;
                    Assert.True(c.Teamplay >= 0.50f, $"seed {p.Seed}: a medic {c}");
                    break;
            }
            // The older traits say the same as the twelve they come from.
            Assert.Equal(c.Stubbornness, Character.Of(p).Stubborn);
            Assert.Equal(c.Aggression > 0.5f, p.Aggression > 0.55f);
            if (c.Resources == ResourceHabit.Compulsive)
                Assert.True(p.ReloadHabit > 0.6f);
            if (c.Resources == ResourceHabit.Forgetful)
                Assert.True(p.ReloadHabit < 0.4f);
        }
        Assert.Equal(7, seen);
    }

    [Fact]
    public void Every_way_of_thinking_is_about_and_shows_on_MindFrame()
    {
        Persona[] people = [.. People(1000)];
        void Shares<T>(Func<MindFrame, T> of) where T : struct, Enum
        {
            foreach (T kind in Enum.GetValues<T>())
                Assert.InRange(people.Average(p => of(p).Equals(kind) ? 1f : 0f), 0.15f, 0.6f);
        }
        Shares(m => m.FocusStyle);
        Shares(m => m.DuelMentality);
        Shares(m => m.PushTempo);
        Shares(m => m.PressureResponse);
        Shares(m => m.ResourceHabit);
        // The good read their screen sooner, and a scanner sooner than one with eyes for one thing.
        float Hud(Func<Persona, bool> who) => people.Where(who).Average(p => ((MindFrame)p).HudAttentionDelayS);
        Assert.True(Hud(p => p.Skill > 1) < 0.6f * Hud(p => p.Skill < -1));
        Assert.True(Hud(p => p.Profile!.Focus == FocusStyle.Scanner) < 0.6f * Hud(p => p.Profile!.Focus == FocusStyle.TunnelVision));

        MindFrame before = Persona.Generate(Seed(3), null, unified: false);
        Assert.Equal((FocusStyle.Balanced, DuelMentality.Balanced, PushTempo.Balanced, PressureResponse.Balanced, ResourceHabit.Normal, 0f),
            (before.FocusStyle, before.DuelMentality, before.PushTempo, before.PressureResponse, before.ResourceHabit, before.HudAttentionDelayS));
    }

    // ---- the switch ----

    /// <summary>Off, a seed gives the very persona it gave before V2-C: the digest is of the build of 2026-12-24 before it.</summary>
    [Fact]
    public void Off_everyone_is_who_they_were()
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 1; i <= 1000; i++)
        {
            Persona p = Persona.Generate(Seed(i), null, unified: false);
            Assert.Null(p.Profile);
            hash.AppendData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(p) + JsonSerializer.Serialize(Character.Of(p))));
        }
        Assert.Equal("5B68D452EE0AC2DAAFAA697A983433DF8023C9D57A3C410C8A0E3BBADCA3ABD1", Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary>On or off, whoever is in a seat has the same name, kind, skill, quirks and hands: only the character is drawn anew.</summary>
    [Fact]
    public void A_seed_keeps_its_name_kind_skill_and_hands()
    {
        for (int i = 1; i <= 300; i++)
        {
            Persona on = Persona.Generate(Seed(i)), off = Persona.Generate(Seed(i), null, unified: false);
            Assert.Equal((off.Name, off.Archetype, off.Skill, off.Savvy, off.Reaction, off.AimNoise, off.SpotDistance, off.SpeedMult, off.FovHalfAngle, off.PassingSide),
                (on.Name, on.Archetype, on.Skill, on.Savvy, on.Reaction, on.AimNoise, on.SpotDistance, on.SpeedMult, on.FovHalfAngle, on.PassingSide));
            Assert.Equal(off.Quirks, on.Quirks);
            Assert.Equal(off.Signatures, on.Signatures);
        }
        Persona better = Persona.Generate(Seed(1)).WithSkillOffset(0.4f);
        Assert.Equal(better.Skill, better.Profile!.Skill);
        Assert.Equal(Persona.Generate(Seed(1)).Profile!.Core, better.Profile.Core);
    }

    /// <summary>What a body is told of who sits where: all of it there, over the wire as it was sent, and the same people with the switch off.</summary>
    [Fact]
    public void SeatTake_still_says_who_it_is()
    {
        List<SeatTake> Seated(bool unified)
        {
            GridMap map = MapGenerator.Generate(3, 90);
            TuningProfile tuning = new();
            tuning.Individuality.UnifiedProfile = unified;
            BrainOptions options = new() { Seed = 5, Tuning = tuning };
            Simulation sim = new(map, 4);
            using WireLink link = new(map, options);
            Assert.True(link.Hello(sim.BuildManifest()).MapLoaded);
            link.Frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = [.. Enumerable.Range(0, 4).Select(i => new SeatInfo { Slot = i, Team = i % 2 })] });
            List<SeatTake> takes = [];
            while (takes.Count < 4 && link.Frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
                if (type == MessageType.SeatTake)
                {
                    SeatTake take = Json.Decode<SeatTake>(payload.Span);
                    Assert.Equal(Json.Encode(take), payload.ToArray());
                    takes.Add(take);
                }
            return takes;
        }
        List<SeatTake> on = Seated(true), off = Seated(false);
        Assert.Equal(off.Select(t => (t.Slot, t.Name, t.AccountId, t.Archetype, t.Skill)), on.Select(t => (t.Slot, t.Name, t.AccountId, t.Archetype, t.Skill)));
        Assert.All(on, t =>
        {
            Assert.True(Enum.TryParse(t.Archetype, ignoreCase: true, out PlayArchetype _));
            Assert.InRange(Assert.NotNull(t.Leadership), 0f, 1f);
            Assert.Equal(["engineer", "medic"], t.Affinities!.Keys.Order());
            Assert.All(t.Affinities.Values, v => Assert.InRange(v, 0f, 1f));
        });
    }

    // ---- what it is there for, and the shooter's jobs ----

    private static World Lobby(int bots, bool unified = true, ulong seed = 1)
    {
        GridMap map = MapGenerator.Generate(5, 160);
        Simulation sim = new(map, 7);
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        TuningProfile tuning = new();
        tuning.Individuality.UnifiedProfile = unified;
        Manifest manifest = sim.BuildManifest();
        manifest.Vehicles = [new VehicleSpec { Id = 0, Class = "wheeled", Moves = true, Health = 200, ReachM = 4, Seats = [new SeatSpec { Role = "driver", Mode = "drive" }] }]; // so that every job can be had
        World world = new(1, manifest, map, new BrainOptions { Seed = seed, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        return world;
    }

    [Fact]
    public void Every_motive_and_every_one_of_the_shooters_jobs_is_taken_up()
    {
        List<(MatchMotivation Motive, ShooterRole Role, Persona Who)> all = [];
        for (ulong seed = 1; seed <= 6; seed++)
            all.AddRange(Lobby(64, seed: seed).Agents.Select(a => (a.Wants.Motive, ShooterRoles.RoleOf(a.Wants.Job), a.P)));
        foreach (MatchMotivation m in Enum.GetValues<MatchMotivation>())
            Assert.InRange(all.Count(x => x.Motive == m) / (float)all.Count, 0.02f, 0.4f);
        foreach (ShooterRole r in Enum.GetValues<ShooterRole>().Where(r => r != ShooterRole.None))
            Assert.InRange(all.Count(x => x.Role == r) / (float)all.Count, 0.015f, 0.2f);
        Assert.InRange(all.Count(x => x.Role != ShooterRole.None) / (float)all.Count, 0.2f, 0.55f);
        Assert.DoesNotContain(all, x => x.Role == ShooterRole.Raider && x.Motive == MatchMotivation.StatProtector);
        Assert.DoesNotContain(all, x => x.Role == ShooterRole.BacklineDuelist && x.Who.Archetype == PlayArchetype.Rusher);
        // A motive goes with who it is.
        float Spite(bool grudge) => all.Where(x => x.Motive == MatchMotivation.GrudgeHunter == grudge).Average(x => x.Who.Profile!.Spite);
        Assert.True(Spite(true) > Spite(false) + 0.1f, $"{Spite(true):F2} against {Spite(false):F2}");
    }

    [Fact]
    public void A_job_and_the_motive_under_it_both_tell_and_off_the_job_alone()
    {
        World on = Lobby(2), off = Lobby(2, unified: false);
        float Objective(World w, MatchMotivation motive, ShooterRole role, bool jobOnly)
        {
            Agent a = w.Agents[0];
            (a.Wants.Motive, a.Wants.Job, a.Wants.JobOnly) = (motive, ShooterRoles.LeanOf(role), jobOnly);
            AgentBias bias = new() { ObjectiveMult = 1, ChaseMult = 1, HuntMult = 1, CampMult = 1 };
            w.Mind.ApplyIndividualityBias(a, ref bias);
            return bias.ObjectiveMult;
        }
        Assert.True(Objective(on, MatchMotivation.PlayToWin, ShooterRole.Strategist, false) > Objective(on, MatchMotivation.JustVibing, ShooterRole.Strategist, false));
        Assert.Equal(Objective(off, MatchMotivation.PlayToWin, ShooterRole.Strategist, true), Objective(off, MatchMotivation.JustVibing, ShooterRole.Strategist, true));
        Assert.All(Lobby(32, unified: false).Agents, a => Assert.Equal(a.Wants.Job is not null, a.Wants.JobOnly));
        Assert.All(Lobby(32).Agents, a => Assert.False(a.Wants.JobOnly));
    }

    // ---- tuning files ----

    /// <summary>A tuning file from before V2-C, and one with keys that are gone, still load.</summary>
    [Fact]
    public void Tuning_files_of_before_still_load()
    {
        TuningProfile old = TuningProfile.LoadFromJson("""
            { "individuality": { "enabled": true, "agenda": { "weights": [0.4, 0.1], "grudge_lives_min": 2, "retired_key": 3 }, "character_spread": 0.6, "persona": { "boldness": 1 },
              "plans": { "goal_weights": [0.5, 0.1], "old_agendas": true } }, "archetypes": { "shares": { "camper": 1 }, "style_spread": 0.4 }, "gone_altogether": { "x": [1, 2] } }
            """);
        Assert.True(old.Individuality.UnifiedProfile);
        Assert.Equal(2, old.Individuality.Agenda.GrudgeLivesMin);
        Assert.Equal(PlayArchetype.Camper, Persona.Generate(5, old.Archetypes).Archetype);
        Assert.False(TuningProfile.LoadFromJson("""{ "individuality": { "unified_profile": false } }""").Individuality.UnifiedProfile);
    }
}
