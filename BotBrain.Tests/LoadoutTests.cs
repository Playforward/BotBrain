using System.Net;
using System.Text.RegularExpressions;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Core.Loadouts;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Custom loadouts, shopping, progression and looks (ATTACH-PROTOCOL 5.4), on the sandbox's two made-up games.
/// </summary>
public sealed class LoadoutTests
{
    private static IEnumerable<Persona> PersonasOf(PlayArchetype archetype, int count, ulong from = 1) =>
        Enumerable.Range(0, 200_000).Select(i => Persona.Generate(from + (ulong)i)).Where(p => p.Archetype == archetype).Take(count);

    private static Persona OneOf(Func<Persona, bool> pick, ulong from = 1) =>
        Enumerable.Range(0, 200_000).Select(i => Persona.Generate(from + (ulong)i)).First(pick);

    private static LoadoutStateMessage State(int level, int currency = 0, int skillPoints = 0, params string[] owned) =>
        new() { Slot = 0, Level = level, Currency = currency, SkillPoints = skillPoints, OwnedIds = [.. owned] };

    private static void AssertAllLegal(ProgressionSpec rules, LoadoutStateMessage state, LoadoutUpdateMessage update, int team = 0)
    {
        LoadoutCatalog catalog = new(rules);
        // What the soldier owns after the purchases asked for (the planner only asks for what it may buy).
        LoadoutHoldings holdings = new(catalog, state, team);
        foreach (string id in update.BuyIds)
        {
            CatalogItemSpec item = catalog.Find(id)!;
            Assert.True(holdings.Buyable(item), $"asked to buy {id}, which it cannot");
            holdings.Buy(item);
        }
        foreach (CustomLoadoutSpec loadout in update.Loadouts)
        {
            List<string> errors = LoadoutValidator.Validate(catalog, loadout, holdings, state.BudgetOverride ?? rules.Budget);
            Assert.True(errors.Count == 0, $"slot {loadout.Index}: {string.Join("; ", errors)}");
        }
    }

    // ---- the wire ----

    [Fact]
    public void Loadout_messages_round_trip_and_an_old_manifest_has_no_rules()
    {
        Manifest manifest = new() { Title = "t", Progression = SandboxLoadouts.Pool34() };
        byte[] bytes = Json.Encode(manifest);
        string text = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"progression\"", text);
        Assert.Contains("\"required_children\"", text);
        Manifest back = Json.Decode<Manifest>(bytes);
        Assert.NotNull(back.Progression);
        Assert.Equal(34, back.Progression!.Budget);
        Assert.Equal(manifest.Progression.Catalog.Count, back.Progression.Catalog.Count);

        Manifest old = Json.Decode<Manifest>(Json.Encode(new Manifest { Title = "old" }));
        Assert.Null(old.Progression);
        Assert.DoesNotContain("loadout_rules", System.Text.Encoding.UTF8.GetString(Json.Encode(new Manifest())));

        LoadoutUpdateMessage update = new() { Slot = 3, BuyIds = ["a"], Loadouts = [new CustomLoadoutSpec { Index = 1, Slots = { ["primary"] = ["x"] } }], PreferredSlot = 1 };
        LoadoutUpdateMessage update2 = Json.Decode<LoadoutUpdateMessage>(Json.Encode(update));
        Assert.Equal(3, update2.Slot);
        Assert.Equal("x", update2.Loadouts[0].Slots["primary"][0]);
        Assert.Equal((byte)16, (byte)MessageType.LoadoutState);
        Assert.Equal((byte)17, (byte)MessageType.LoadoutUpdate);
    }

    [Fact]
    public void A_body_with_rules_gets_an_answer_over_the_link_and_one_without_gets_none()
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        MemoryMapStore store = new();
        store.Add(map);
        using BrainServer server = new(store, new BrainOptions { Seed = 9 });
        int port = server.Start(IPAddress.Loopback, 0);

        foreach (bool withRules in new[] { true, false })
        {
            using AttachClient client = new();
            List<SeatTake> seats = [];
            ManualResetEventSlim answered = new(false);
            LoadoutUpdateMessage? got = null;
            client.SeatTaken += t => { lock (seats) seats.Add(t); };
            client.LoadoutUpdateReceived += u => { got = u; answered.Set(); };
            Manifest manifest = new()
            {
                Title = "test", Build = "1", Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
                Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
                KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, RangeM = [5, 60] }.ToKit()],
                Progression = withRules ? SandboxLoadouts.Pool34() : null,
            };
            manifest.SetControl(new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire"] });
            Assert.True(client.Connect("127.0.0.1", port, manifest).MapLoaded);
            client.SendSeats(new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }] });
            Assert.True(client.WaitForSeats(1));
            client.SendLoadoutState(State(level: 4, currency: 2000));
            bool arrived = answered.Wait(3000, TestContext.Current.CancellationToken);
            Assert.Equal(withRules, arrived);
            if (withRules)
            {
                Assert.NotNull(got);
                Assert.Equal(0, got!.Slot);
                Assert.NotEmpty(got.Loadouts);
                AssertAllLegal(SandboxLoadouts.Pool34(), State(4, 2000), got);
            }
        }
    }

    // ---- point budgets: trading one thing for another ----

    [Fact]
    public void A_medic_under_a_34_point_budget_drops_something_heavy_to_carry_the_medkit()
    {
        ProgressionSpec rules = SandboxLoadouts.Pool34();
        LoadoutCatalog catalog = new(rules);
        int carried = 0, total = 0;
        foreach (Persona medic in PersonasOf(PlayArchetype.Medic, 40))
        {
            LoadoutStateMessage state = State(level: 10, currency: 0, skillPoints: 0, "medkit", "reddot", "reddot_smg", "acog", "foregrip");
            LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, medic, 0);
            AssertAllLegal(rules, state, update);
            CustomLoadoutSpec main = update.Loadouts.Single(l => l.Index == 0);
            Assert.True(LoadoutValidator.CostOf(catalog, main) <= 34);
            Assert.Single(main.Slots["primary"]);
            total++;
            if (main.Slots.GetValueOrDefault("gear")?.Contains("medkit") == true)
            {
                carried++;
                // The medkit (10) did not come with everything else at full weight.
                bool heavyArmour = main.Slots["armor"].Contains("armor_heavy");
                bool heavyWeapon = main.Slots.GetValueOrDefault("heavy") is { Count: > 0 };
                bool secondary = main.Slots.GetValueOrDefault("secondary") is { Count: > 0 };
                Assert.False(heavyArmour && heavyWeapon && secondary && main.Slots["gear"].Count == 2 && main.Slots["primary"][0] == "lmg_starter");
            }
        }
        Assert.True(carried >= total * 0.85, $"{carried} of {total} medics carry the medkit in their signature slot");
    }

    [Fact]
    public void A_flanker_in_a_pick_ten_game_drops_the_secondary_for_a_quiet_sighted_gun()
    {
        ProgressionSpec rules = SandboxLoadouts.ClassSlots(budget: 10);
        LoadoutCatalog catalog = new(rules);
        int dropped = 0, quietSighted = 0, smoke = 0, perks2 = 0, n = 0;
        foreach (Persona flanker in PersonasOf(PlayArchetype.Flanker, 40))
        {
            LoadoutStateMessage state = State(level: 10);
            state.ItemUsage = new() { ["carbine"] = new ItemUsageRecord { Kills = 25 } }; // the silencer is unlocked by use
            LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, flanker, 0);
            AssertAllLegal(rules, state, update);
            CustomLoadoutSpec main = update.Loadouts.Single(l => l.Index == 0);
            Assert.True(LoadoutValidator.CostOf(catalog, main) <= 10);
            n++;
            if (main.Slots.GetValueOrDefault("secondary") is not { Count: > 0 })
                dropped++;
            List<string> attached = main.Slots.GetValueOrDefault("attachment") ?? [];
            if (attached.Contains("silencer_b") && attached.Any(a => a is "red_dot_b" or "holo_b" or "long_scope_b"))
                quietSighted++;
            if (main.Slots.GetValueOrDefault("gear")?.Contains("smoke_b") == true)
                smoke++;
            if ((main.Slots.GetValueOrDefault("perk")?.Count ?? 0) >= 2)
                perks2++;
        }
        Assert.True(dropped >= n * 0.7, $"{dropped} of {n} dropped the secondary; {quietSighted} quiet+sighted, {perks2} two perks, {smoke} smoke");
        Assert.True(quietSighted >= n * 0.7, $"{quietSighted} of {n} run suppressor + optic");
        Assert.True(perks2 >= n * 0.75, $"{perks2} of {n} take two perks or more");
        Assert.True(smoke >= n * 0.5, $"{smoke} of {n} carry smoke");
    }

    [Fact]
    public void A_slot_per_category_game_obeys_counts_uniqueness_exclusive_groups_and_parents_for_everyone()
    {
        ProgressionSpec rules = SandboxLoadouts.ClassSlots();
        LoadoutCatalog catalog = new(rules);
        for (ulong seed = 1; seed <= 300; seed++)
        {
            Persona p = Persona.Generate(seed);
            LoadoutStateMessage state = State(level: 1 + (int)(seed % 10));
            LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, p, 0);
            AssertAllLegal(rules, state, update);
            Assert.Equal(3, update.Loadouts.Count);
            foreach (CustomLoadoutSpec l in update.Loadouts)
            {
                Assert.Single(l.Slots["primary"]);
                Assert.Single(l.Slots["secondary"]);
                Assert.True((l.Slots.GetValueOrDefault("attachment")?.Count ?? 0) <= 2);
                Assert.True((l.Slots.GetValueOrDefault("attachment") ?? []).Count(a => catalog.Find(a)!.ExclusiveGroup == "optic") <= 1);
                Assert.True((l.Slots.GetValueOrDefault("perk")?.Count ?? 0) <= 3);
            }
            Assert.NotNull(update.ProfileSlots);
            foreach (string profile in new[] { "head", "voice", "emblem", "calling_card", "icon" })
                Assert.Single(update.ProfileSlots![profile]);
        }
    }

    [Fact]
    public void The_validator_names_every_broken_rule()
    {
        ProgressionSpec rules = SandboxLoadouts.Pool34();
        rules.Catalog.First(i => i.Id == "armor_heavy").Teams = [1];
        LoadoutCatalog catalog = new(rules);
        LoadoutHoldings holdings = new(catalog, State(level: 20, 0, 0, "suppressor"), team: 0);
        CustomLoadoutSpec Kit(params (string Cat, string[] Ids)[] slots)
        {
            CustomLoadoutSpec l = new();
            foreach ((string cat, string[] ids) in slots)
                l.Slots[cat] = [.. ids];
            return l;
        }
        List<string> Errors(CustomLoadoutSpec l) => LoadoutValidator.Validate(catalog, l, holdings, 34);

        CustomLoadoutSpec good = Kit(("primary", ["rifle_starter"]), ("primary_sight", ["irons"]), ("armor", ["armor_med"]), ("outfit", ["outfit_med"]));
        Assert.Empty(Errors(good));
        Assert.Contains(Errors(Kit(("primary", ["lmg_starter"]), ("primary_sight", ["irons"]), ("heavy", ["launcher_dumb"]), ("secondary", ["pistol"]),
            ("gear", ["repairkit", "first_aid"]), ("armor", ["armor_med"]), ("outfit", ["outfit_med"]))), e => e.Contains("budget"));      // 8+4+2+16+6 = 36
        Assert.Contains(Errors(Kit(("primary", ["rifle_starter"]), ("primary_sight", ["irons"]), ("armor", ["armor_heavy"]), ("outfit", ["outfit_heavy"]))), e => e.Contains("team"));
        Assert.Contains(Errors(Kit(("primary", ["rifle_pro"]), ("primary_sight", ["irons"]), ("armor", ["armor_med"]), ("outfit", ["outfit_med"]))), e => e.Contains("not owned"));
        Assert.Contains(Errors(Kit(("primary", ["lmg_starter"]), ("primary_sight", ["irons"]), ("primary_muzzle", ["suppressor"]), ("armor", ["armor_med"]), ("outfit", ["outfit_med"]))), e => e.Contains("does not fit"));
        Assert.Contains(Errors(Kit(("primary", ["rifle_starter"]), ("armor", ["armor_med"]), ("outfit", ["outfit_med"]))), e => e.Contains("needs something in primary_sight"));
        Assert.Contains(Errors(Kit(("primary", ["rifle_starter"]), ("primary_sight", ["irons"]), ("armor", ["armor_med"]), ("outfit", ["outfit_light"]))), e => e.Contains("does not fit"));
        Assert.Contains(Errors(Kit(("primary", ["rifle_starter"]), ("primary_sight", ["irons"]), ("armor", ["armor_med"]))), e => e.Contains("outfit"));
        Assert.Contains(Errors(Kit(("primary", ["rifle_starter"]), ("primary_sight", ["irons"]), ("gear", ["frag", "frag"]), ("armor", ["armor_med"]), ("outfit", ["outfit_med"]))), e => e.Contains("twice"));
        Assert.Contains(Errors(Kit(("primary_sight", ["irons"]), ("armor", ["armor_med"]), ("outfit", ["outfit_med"]))), e => e.Contains("primary"));
    }

    // ---- shopping ----

    [Fact]
    public void A_player_a_level_away_from_a_signature_gun_saves_instead_of_buying_filler()
    {
        ProgressionSpec Rules(bool withDream)
        {
            ProgressionSpec rules = new()
            {
                SlotCount = 1,
                Categories = [new() { Id = "primary", Role = LoadoutRoles.Primary, Min = 1, Max = 1 }, new() { Id = "gear", Role = LoadoutRoles.Equipment, Min = 0, Max = 2 }],
                Catalog =
                [
                    new() { Id = "starter", Categories = ["primary"], Tags = ["assault"] },
                    new() { Id = "trinket", Categories = ["gear"], Price = 500, Tags = ["frag"] },
                ],
            };
            if (withDream)
                rules.Catalog.Add(new() { Id = "dream", Categories = ["primary"], Price = 2000, UnlockLevel = 6, PowerTier = 0.8f, Tags = ["sniper", "optic_long"] });
            return rules;
        }
        int saved = 0, controlBought = 0, n = 0;
        foreach (Persona camper in PersonasOf(PlayArchetype.Camper, 30))
        {
            n++;
            LoadoutUpdateMessage saving = LoadoutMind.Plan(Rules(true), State(level: 5, currency: 1800), camper, 0);
            if (!saving.BuyIds.Contains("trinket"))
                saved++;
            LoadoutUpdateMessage control = LoadoutMind.Plan(Rules(false), State(level: 5, currency: 1800), camper, 0);
            if (control.BuyIds.Contains("trinket"))
                controlBought++;
        }
        Assert.True(saved >= n * 0.9, $"{saved} of {n} saved for the dream gun");
        Assert.True(controlBought >= n * 0.6, $"{controlBought} of {n} bought the trinket when nothing better was close");
    }

    [Fact]
    public void A_skill_s_prerequisite_is_bought_first_and_purchase_groups_come_whole()
    {
        ProgressionSpec rules = SandboxLoadouts.Pool34();
        Persona p = OneOf(x => x.Archetype == PlayArchetype.Duelist);
        LoadoutStateMessage state = State(level: 8, currency: 1500, skillPoints: 5);
        LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, p, 0);
        AssertAllLegal(rules, state, update);
        int reload = update.BuyIds.IndexOf("skill_reload"), reload2 = update.BuyIds.IndexOf("skill_reload2");
        if (reload2 >= 0)
            Assert.True(reload >= 0 && reload < reload2);
        SandboxLoadouts.StandInServer server = new(rules);
        server.Join(0, 0, level: 8, currency: 1500, skillPoints: 5);
        server.Apply(new LoadoutUpdateMessage { Slot = 0, BuyIds = ["skill_reload2", "reddot"] });
        Assert.Contains("skill_reload2", server.Records[0].Refused); // its prerequisite is not owned
        Assert.Contains("reddot_smg", server.Records[0].Owned);       // the group came with it
    }

    // ---- tonight's challenge ----

    [Fact]
    public void A_challenge_grinder_opens_on_the_slot_that_serves_the_grind_and_no_slot_is_rebuilt_for_it()
    {
        ProgressionSpec rules = SandboxLoadouts.Pool34();
        LoadoutCatalog catalog = new(rules);
        Persona p = OneOf(x => x.Archetype == PlayArchetype.Duelist);
        LoadoutTuning always = new() { GrindSlotChance = 1f };
        static CustomLoadoutSpec L(int index, params string[] gear) =>
            new() { Index = index, Slots = { ["primary"] = ["rifle_starter"], ["gear"] = [.. gear] } };
        List<CustomLoadoutSpec> slots = [L(0, "frag"), L(1, "medkit"), L(2)];

        Assert.Equal(1, LoadoutMind.GrindSlot(catalog, slots, GrindFocus.Medic, p, 7, always));
        Assert.Equal(0, LoadoutMind.GrindSlot(catalog, slots, GrindFocus.Explosives, p, 7, always)); // the signature already serves it
        Assert.Equal(0, LoadoutMind.GrindSlot(catalog, slots, GrindFocus.Repair, p, 7, always));     // nothing serves it: stay on the signature
        Assert.Equal(0, LoadoutMind.GrindSlot(catalog, slots, GrindFocus.None, p, 7, always));
        Assert.Equal(0, LoadoutMind.GrindSlot(catalog, slots, GrindFocus.Medic, p, 7, new LoadoutTuning { GrindSlotChance = 0f }));

        // Through the whole plan: the builds are the same whatever the grind; only the opening slot may move.
        LoadoutStateMessage state = State(level: 12, currency: 6000, skillPoints: 6, "medkit", "rifle_pro");
        LoadoutUpdateMessage plain = LoadoutMind.Plan(rules, state, p, 0, always);
        LoadoutUpdateMessage medic = LoadoutMind.Plan(rules, state, p, 0, always, GrindFocus.Medic);
        Assert.Equal(0, plain.PreferredSlot);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(plain.Loadouts), System.Text.Json.JsonSerializer.Serialize(medic.Loadouts));
        Assert.Equal(plain.BuyIds, medic.BuyIds);
        AssertAllLegal(rules, state, medic);
        CustomLoadoutSpec opening = Assert.Single(medic.Loadouts, l => l.Index == medic.PreferredSlot);
        if (medic.PreferredSlot != 0)
            Assert.Contains("medkit", opening.Slots.Values.SelectMany(v => v));
    }

    // ---- across matches: a server-owned record grows ----

    [Fact]
    public void A_level_one_bot_starts_with_nothing_bought_and_grows_over_matches_on_the_server_s_record()
    {
        ProgressionSpec rules = SandboxLoadouts.Pool34();
        Persona medic = OneOf(x => x.Archetype == PlayArchetype.Medic);
        SandboxLoadouts.StandInServer server = new(rules);
        server.Join(0, 0);
        LoadoutUpdateMessage first = LoadoutMind.Plan(rules, server.StateOf(0), medic, 0);
        Assert.DoesNotContain(first.BuyIds, id => rules.Catalog.First(i => i.Id == id).Price > 0);
        server.Apply(first);
        CustomLoadoutSpec start = server.Records[0].Loadouts[0];
        Assert.All(start.Slots.Values.SelectMany(v => v), id => Assert.Equal(0, rules.Catalog.First(i => i.Id == id).Price));
        string head = server.Records[0].Profile["head"][0], voice = server.Records[0].Profile["voice"][0];

        for (int match = 0; match < 5; match++)
        {
            server.EndMatch(0, xp: 500, kills: 4);
            LoadoutStateMessage state = server.StateOf(0);
            LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, medic, 0);
            AssertAllLegal(rules, state, update);
            server.Apply(update);
            Assert.Empty(server.Records[0].Refused);
            Assert.Equal(head, server.Records[0].Profile["head"][0]);
            Assert.Equal(voice, server.Records[0].Profile["voice"][0]);
        }
        SandboxLoadouts.StandInServer.Record r = server.Records[0];
        Assert.True(r.Level >= 6);
        Assert.Contains("medkit", r.Owned);
        Assert.Contains("medkit", r.Loadouts[0].Slots["gear"]);
    }

    [Fact]
    public void Earned_unlocks_are_shown_off_by_show_offs_and_ignored_by_purists_while_faces_stay()
    {
        ProgressionSpec rules = SandboxLoadouts.ClassSlots();
        Persona showOff = OneOf(x => x.Aesthetic == AestheticStyle.ShowOff && x.Archetype is PlayArchetype.Duelist or PlayArchetype.Flanker);
        Persona purist = OneOf(x => x.Aesthetic == AestheticStyle.DefaultPurist && x.Archetype is PlayArchetype.Duelist or PlayArchetype.Flanker);
        SandboxLoadouts.StandInServer server = new(rules);
        server.Join(0, 0);
        server.Join(1, 0);
        (int Slot, Persona P)[] players = [(0, showOff), (1, purist)];
        foreach ((int slot, Persona p) in players)
            server.Apply(LoadoutMind.Plan(rules, server.StateOf(slot), p, 0));
        Dictionary<int, (string Head, string Voice)> faces = players.ToDictionary(x => x.Slot, x => (server.Records[x.Slot].Profile["head"][0], server.Records[x.Slot].Profile["voice"][0]));
        Assert.Equal("card_plain", server.Records[1].Profile["calling_card"][0]);

        for (int match = 0; match < 3; match++)
            foreach ((int slot, Persona p) in players)
            {
                // Carbine kills unlock the silencer; the medal comes in the second match.
                server.EndMatch(slot, xp: 400, kills: 6, awards: match == 1 ? ["medal_marksman"] : null);
                if (server.Records[slot].Loadouts[0].Slots["primary"][0] != "carbine")
                    server.Records[slot].Usage["carbine"] = new ItemUsageRecord { Kills = 30 };
                LoadoutStateMessage state = server.StateOf(slot);
                LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, p, 0);
                AssertAllLegal(rules, state, update);
                server.Apply(update);
                Assert.Equal(faces[slot], (server.Records[slot].Profile["head"][0], server.Records[slot].Profile["voice"][0]));
            }
        Assert.Equal("card_medal", server.Records[0].Profile["calling_card"][0]);
        Assert.Equal("card_plain", server.Records[1].Profile["calling_card"][0]);
        Assert.Contains("silencer_b", server.Records[0].Loadouts.Values.SelectMany(l => l.Slots.GetValueOrDefault("attachment") ?? []));
    }

    [Fact]
    public void A_saved_build_that_still_works_is_kept_unless_clearly_beaten()
    {
        ProgressionSpec rules = SandboxLoadouts.Pool34();
        Persona p = OneOf(x => x.Archetype == PlayArchetype.Duelist);
        LoadoutStateMessage state = State(level: 3);
        LoadoutUpdateMessage first = LoadoutMind.Plan(rules, state, p, 0);
        state.CurrentLoadouts = first.Loadouts;
        LoadoutUpdateMessage second = LoadoutMind.Plan(rules, state, p, 0);
        Assert.Equal(first.Loadouts.Count, second.Loadouts.Count);
        for (int i = 0; i < first.Loadouts.Count; i++)
            Assert.True(LoadoutPlanner.SameItems(first.Loadouts[i], second.Loadouts[i]), $"slot {i} changed with nothing new");
    }

    [Fact]
    public void Every_tag_the_sandbox_games_use_is_in_the_vocabulary_and_every_build_is_legal_for_every_archetype()
    {
        foreach (ProgressionSpec rules in new[] { SandboxLoadouts.Pool34(), SandboxLoadouts.ClassSlots(), SandboxLoadouts.ClassSlots(10) })
        {
            Assert.All(rules.Catalog.SelectMany(i => i.Tags), t => Assert.True(LoadoutTags.IsKnown(t), t));
            foreach (PlayArchetype archetype in Enum.GetValues<PlayArchetype>())
                foreach (Persona p in PersonasOf(archetype, 5))
                    foreach (int level in new[] { 1, 5, 12 })
                    {
                        LoadoutStateMessage state = State(level, currency: level * 900, skillPoints: level);
                        AssertAllLegal(rules, state, LoadoutMind.Plan(rules, state, p, 0));
                    }
        }
    }

    // ---- no real game named ----

    [Fact]
    public void The_loadout_code_names_no_game()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        string[] files =
        [
            .. Directory.GetFiles(Path.Combine(root, "BotBrain.Core/Loadouts"), "*.cs"),
            Path.Combine(root, "BotBrain.Core/Mind/MindSystem.Loadouts.cs"),
            Path.Combine(root, "BotBrain.Protocol/Loadouts.cs"),
            Path.Combine(root, "BotBrain.Sandbox/SandboxLoadouts.cs"),
        ];
        Regex games = new(@"\b(mag|gci|sver|valor|raven|cod|killzone|battlefield|halo|insurgency|supply depot)\b", RegexOptions.IgnoreCase);
        foreach (string file in files)
        {
            Assert.True(File.Exists(file), file);
            foreach (string line in File.ReadLines(file))
                Assert.False(games.IsMatch(line), $"{Path.GetFileName(file)}: {line.Trim()}");
        }
    }
}
