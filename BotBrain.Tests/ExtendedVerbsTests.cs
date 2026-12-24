using BotBrain.BodyKit;
using System.Net;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class ExtendedVerbsTests
{
    private static GridMap OpenArena()
    {
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        return new GridMap("wave1-open", 64, 64, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(16, 32), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(48, 32), 2),
            new(MapPointKind.Zone, 255, 0, new Vector2(32, 32), 4),
        ]);
    }

    private static ulong WorldSeedForSlot0(Func<Persona, bool> predicate, ulong start = 1)
    {
        for (ulong seed = start; seed < start + 20_000; seed++)
        {
            Persona p = Persona.Generate(seed * 1000003UL + 17UL);
            if (predicate(p))
                return seed;
        }
        throw new InvalidOperationException("No matching world seed found.");
    }

    private static World RunInProcess(Simulation sim, int ticks, ulong seed = 1, Action<Simulation, World>? onTick = null)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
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
            onTick?.Invoke(sim, world);
        }
        world.Close();
        return world;
    }

    [Fact]
    public void Protocol_recoil_and_clan_tag_roundtrip()
    {
        Manifest m = new()
        {
            Title = "proto-check",
            KitCatalog =
            [
                new ItemSheet
                {
                    Id = 1,
                    Class = "rifle",
                    Fire = "auto",
                    Mag = 30,
                    ReloadS = 2.2f,
                    RoundsPerS = 10,
                    RangeM = [5, 60],
                    RecoilPitchDeg = 0.65f,
                    RecoilYawDeg = 0.25f,
                    RecoilRecoverS = 0.30f,
                }.ToKit(),
            ],
        };
        byte[] manifestBytes = Json.Encode(m);
        string manifestText = System.Text.Encoding.UTF8.GetString(manifestBytes);
        Assert.Contains("\"recoil_pitch_deg\"", manifestText);
        Assert.Contains("\"recoil_yaw_deg\"", manifestText);
        Assert.Contains("\"recoil_recover_s\"", manifestText);
        Manifest decodedManifest = Json.Decode<Manifest>(manifestBytes);
        Assert.Equal(0.65f, decodedManifest.KitCatalog[0].Resource.RecoilPitchDeg, 3);
        Assert.Equal(0.25f, decodedManifest.KitCatalog[0].Resource.RecoilYawDeg, 3);
        Assert.Equal(0.30f, decodedManifest.KitCatalog[0].Resource.RecoilRecoverS, 3);

        SeatTake tagged = new() { Slot = 2, Name = "kazu91_jp", AccountId = "bot-1", PartyId = 0, ClanTag = "KDR" };
        byte[] taggedBytes = Json.Encode(tagged);
        Assert.Contains("\"clan_tag\":\"KDR\"", System.Text.Encoding.UTF8.GetString(taggedBytes));
        SeatTake decodedTag = Json.Decode<SeatTake>(taggedBytes);
        Assert.Equal("KDR", decodedTag.ClanTag);

        SeatTake untagged = new() { Slot = 3, Name = "danny88", AccountId = "bot-2" };
        Assert.DoesNotContain("clan_tag", System.Text.Encoding.UTF8.GetString(Json.Encode(untagged)));
    }

    [Fact]
    public void Baseline_manifest_without_optional_verbs_never_emits_extended_bits()
    {
        Simulation sim = new(MapGenerator.Generate(11, 128), 11) { ExtendedVerbs = false };
        for (int i = 0; i < 12; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));

        uint disallowed = Simulation.BitAim | Simulation.BitCrouch | Simulation.BitProne
            | Simulation.BitJump | Simulation.BitMelee | Simulation.BitSwapWeapon;
        uint seenExtended = 0;
        RunInProcess(sim, 15 * Simulation.TickHz, seed: 11, onTick: (s, _) =>
        {
            foreach (SimPlayer p in s.Players)
                seenExtended |= p.Held & disallowed;
        });

        Assert.Equal(0u, seenExtended);
    }

    [Fact]
    public void Extended_verbs_trigger_aim_crouch_or_prone_and_respect_turn_cap()
    {
        Simulation sim = new(MapGenerator.Generate(21, 128), 21) { ExtendedVerbs = true };
        for (int i = 0; i < 16; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));

        RunInProcess(sim, 40 * Simulation.TickHz, seed: 21);

        int totalAim = sim.Players.Sum(p => p.AimTicks);
        int totalPosture = sim.Players.Sum(p => p.CrouchTicks + p.ProneTicks);
        float maxAllowedStep = Simulation.LookWithAimScale.MaxTurnDegS * (MathF.PI / 180f) * Simulation.Dt + 1e-4f;

        Assert.True(totalAim > 30, $"expected ADS usage in ExtendedVerbs match, saw AimTicks={totalAim}");
        Assert.True(totalPosture > 10, $"expected crouch/prone usage in ExtendedVerbs match, saw Crouch+Prone={totalPosture}");
        Assert.All(sim.Players, p => Assert.True(p.MaxYawStep <= maxAllowedStep, $"yaw step {p.MaxYawStep} exceeded limit {maxAllowedStep}"));
    }

    [Fact]
    public void Close_quarters_enemy_triggers_melee_and_deals_damage()
    {
        GridMap map = OpenArena();
        Simulation sim = new(map, 5) { ExtendedVerbs = true };
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0);
        SimPlayer dummy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(21.4f, 32), yaw: MathF.PI);
        dummy.Health = 500f;

        RunInProcess(sim, 4 * Simulation.TickHz, seed: 5);

        Assert.True(bot.Melees > 0, "expected point-blank bot to trigger melee");
        Assert.True(dummy.Health < 500f, "expected melee to damage close-quarters dummy");
    }

    [Fact]
    public void Empty_primary_mag_close_quarters_triggers_weapon_swap_and_restores_when_clear()
    {
        GridMap map = OpenArena();
        int swapsObserved = 0;
        bool restoredPrimary = false;
        ulong start = 1;
        for (int sample = 0; sample < 6; sample++)
        {
            ulong seed = WorldSeedForSlot0(p => p.Savvy >= 0.75f, start);
            start = seed + 1;

            Simulation sim = new(map, seed) { ExtendedVerbs = true };
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), yaw: 0);
            SimPlayer dummy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(30, 32), yaw: MathF.PI);

            RunInProcess(sim, 12 * Simulation.TickHz, seed: seed, onTick: (s, w) =>
            {
                if (s.Tick == 2)
                    bot.Ammo = 0;
                if (s.Tick == 7 * Simulation.TickHz)
                {
                    // Remove dummy so bot clears enemy sight and swaps back to primary.
                    dummy.Health = 0;
                    dummy.Alive = false;
                    dummy.RespawnTimer = 60f;
                }
            });

            if (bot.WeaponSwaps > 0)
            {
                swapsObserved++;
                if (!bot.UsingSidearm)
                    restoredPrimary = true;
            }
        }

        Assert.True(swapsObserved >= 2, $"expected savvy bots with dry primary to swap weapon, observed {swapsObserved}/6");
        Assert.True(restoredPrimary, "expected bot that swapped to sidearm to swap back once clear");
    }

    [Fact]
    public void Recoil_compensation_gives_high_skill_bots_tighter_vertical_control_than_low_skill()
    {
        GridMap map = OpenArena();

        (float avgAbsPitch, float accuracy) MeasureGroup(bool highSkill)
        {
            float pitchSum = 0;
            int pitchSamples = 0, shots = 0, hits = 0;
            ulong nextSeed = 1;
            for (int i = 0; i < 6; i++)
            {
                ulong seed = WorldSeedForSlot0(p => highSkill ? p.Skill > 1.5f : p.Skill < -1.5f, nextSeed);
                nextSeed = seed + 1;

                Simulation sim = new(map, seed)
                {
                    ExtendedVerbs = true,
                    RifleRecoilPitchDeg = 1.4f,
                    RifleRecoilYawDeg = 0.25f,
                    RifleRecoilRecoverS = 0.35f,
                };
                SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(18, 32), yaw: 0);
                SimPlayer dummy = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(43, 32), yaw: MathF.PI);

                RunInProcess(sim, 10 * Simulation.TickHz, seed: seed, onTick: (_, _) =>
                {
                    dummy.Health = 100f;
                    if (bot.FiredThisTick)
                    {
                        pitchSum += MathF.Abs(bot.Pitch);
                        pitchSamples++;
                    }
                });

                shots += bot.Shots;
                hits += bot.Hits;
            }
            return (pitchSamples > 0 ? pitchSum / pitchSamples : 1f, shots > 0 ? (float)hits / shots : 0f);
        }

        (float highPitch, float highAcc) = MeasureGroup(highSkill: true);
        (float lowPitch, float lowAcc) = MeasureGroup(highSkill: false);

        Assert.True(highAcc > lowAcc, $"expected high-skill accuracy ({highAcc:P1}) > low-skill ({lowAcc:P1}) under heavy recoil");
        Assert.True(highPitch <= lowPitch + 0.01f, $"expected high-skill pitch climb ({highPitch:F4}) <= low-skill ({lowPitch:F4})");
    }

    [Fact]
    public void Gamertag_generator_has_high_uniqueness_global_mix_and_rare_clan_wraps()
    {
        const int sampleCount = 10_000;
        HashSet<string> unique = new(StringComparer.OrdinalIgnoreCase);
        int wrapCount = 0;
        int intlTagCount = 0;
        for (ulong i = 1; i <= sampleCount; i++)
        {
            string name = Persona.GenerateName(i * 1103515245UL + 12345UL);
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.InRange(name.Length, 3, 16);
            unique.Add(name);
            if (i <= 2000)
            {
                if (name.StartsWith("xX", StringComparison.Ordinal)
                    || name.StartsWith("oO", StringComparison.Ordinal)
                    || name.StartsWith("iTz_", StringComparison.Ordinal))
                {
                    wrapCount++;
                }
                if (name.Contains("_jp", StringComparison.Ordinal)
                    || name.Contains("_de", StringComparison.Ordinal)
                    || name.Contains("_fr", StringComparison.Ordinal)
                    || name.Contains("_es", StringComparison.Ordinal)
                    || name.Contains("_br", StringComparison.Ordinal)
                    || name.Contains("_uk", StringComparison.Ordinal)
                    || name.Contains("_mx", StringComparison.Ordinal)
                    || name.Contains("_se", StringComparison.Ordinal)
                    || name.Contains("_pl", StringComparison.Ordinal)
                    || name.Contains("_au", StringComparison.Ordinal))
                {
                    intlTagCount++;
                }
            }
        }

        Assert.True(unique.Count > 9000, $"expected >9000 unique names out of 10000, got {unique.Count}");
        float wrapShare = wrapCount / 2000f;
        Assert.InRange(wrapShare, 0.025f, 0.085f);
        Assert.True(intlTagCount >= 40, $"expected diverse international tags, saw only {intlTagCount}/2000");

        GridMap map = OpenArena();
        World world = new(1, new Manifest
        {
            Title = "names-256",
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact"] }],
        }, map, new BrainOptions { Seed = 77 });
        HashSet<string> matchNames = new(StringComparer.OrdinalIgnoreCase);
        for (int slot = 0; slot < 256; slot++)
        {
            Persona p = world.AddAgent(slot, slot % 2);
            Assert.True(matchNames.Add(p.Name), $"duplicate name '{p.Name}' at slot {slot}");
        }
        Assert.Equal(256, matchNames.Count);
        world.Close();
    }

    [Fact]
    public void Confirmed_party_members_share_clan_tag_across_wire_and_solos_have_none()
    {
        Simulation sim = new(OpenArena(), 42);
        for (int i = 0; i < 64; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));

        MemoryMapStore store = new();
        store.Add(sim.Map);
        using BrainServer server = new(store, new BrainOptions { ForceFullFidelity = true, Seed = 42 });
        World? closedWorld = null;
        using ManualResetEventSlim done = new(false);
        server.WorldClosed += w =>
        {
            closedWorld = w;
            done.Set();
        };
        int port = server.Start(IPAddress.Loopback, 0);

        RunResult run = new BodyLink("127.0.0.1", port, server.PartiesFor).Run(sim, 30, lockstep: true);
        Assert.Equal(64, run.SeatsTaken);
        Assert.True(done.Wait(5000, TestContext.Current.CancellationToken));
        Assert.NotNull(closedWorld);

        WorldParties parties = closedWorld!.Mind.PartySnapshot();
        Assert.NotNull(parties.ClanTagOf);

        Dictionary<int, List<int>> byParty = [];
        int soloCount = 0;
        for (int slot = 0; slot < 64; slot++)
        {
            int partyId = parties.PartyOf[slot];
            string? worldTag = parties.ClanTagOf![slot];
            string? simTag = sim.Players.First(p => p.Slot == slot).ClanTag;
            Assert.Equal(worldTag, simTag);

            if (partyId < 0)
            {
                soloCount++;
                Assert.Null(worldTag);
            }
            else
            {
                if (!byParty.TryGetValue(partyId, out List<int>? list))
                    byParty[partyId] = list = [];
                list.Add(slot);
            }
        }

        Assert.True(soloCount > 0, "expected solos in 64-bot match");
        Assert.True(byParty.Count >= 2, $"expected confirmed parties in 64-bot match, got {byParty.Count}");

        int taggedParties = 0;
        foreach ((_, List<int> members) in byParty)
        {
            Assert.True(members.Count >= 2, "confirmed party must have at least 2 members");
            string? firstTag = parties.ClanTagOf![members[0]];
            foreach (int slot in members)
                Assert.Equal(firstTag, parties.ClanTagOf[slot]);
            if (firstTag is not null)
            {
                Assert.InRange(firstTag.Length, 2, 4);
                taggedParties++;
            }
        }
        Assert.True(taggedParties >= 1, "expected at least one confirmed party with a ClanTag");
    }
}
