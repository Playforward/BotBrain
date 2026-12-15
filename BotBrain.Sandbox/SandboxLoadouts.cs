using BotBrain.Core;
using BotBrain.Core.Loadouts;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// Two made-up games' custom loadouts (no real game: Rule 3), and a stand-in
/// game server that owns its players' records the way a real one must
/// (Rule 10), for the loadout tests and <c>--loadout-demo</c>:
/// <list type="bullet">
/// <item><see cref="Pool34"/>: a shared point budget (34), currency
/// purchases with level gates and a purchase group, armour with outfits
/// and headgear that must fit it, skills bought with skill points.</item>
/// <item><see cref="ClassSlots"/>: one item per category (or a small
/// point budget, "pick ten"), use-to-unlock attachments, and emblems,
/// calling cards and camos unlocked by awards.</item>
/// </list>
/// Every number here is invented for the tests.
/// </summary>
public static class SandboxLoadouts
{
    private static LoadoutCategorySpec Cat(string id, string role, int min, int max, string? parent = null, string? attach = null, bool profile = false) =>
        new() { Id = id, Role = role, Min = min, Max = max, ParentCategory = parent, AttachSlot = attach, IsProfileSlot = profile };

    private static CatalogItemSpec Item(string id, string category, int cost, int level, int price, float tier, params string[] tags) =>
        new() { Id = id, Categories = [category], BudgetCost = cost, UnlockLevel = level, Price = price, PowerTier = tier, Tags = [.. tags], Label = id };

    /// <summary>A point-budget game: 5 slots, a 34-point pool, currency, skills, armour and outfits.</summary>
    public static LoadoutRulesSpec Pool34()
    {
        string[] rifles = ["rifle_starter", "rifle_pro"], allGuns = ["rifle_starter", "rifle_pro", "smg_a", "shotgun_a", "sniper_starter", "lmg_starter"];
        List<CatalogItemSpec> c =
        [
            With(Item("rifle_starter", "primary", 6, 0, 0, 0f, "assault", "default_starter"), sight: "irons"),
            With(Item("rifle_pro", "primary", 7, 6, 3000, 0.6f, "assault"), sight: "irons"),
            With(Item("smg_a", "primary", 4, 4, 1500, 0.3f, "smg"), sight: "irons"),
            With(Item("shotgun_a", "primary", 5, 8, 2200, 0.4f, "shotgun"), sight: "irons"),
            With(Item("sniper_starter", "primary", 7, 0, 0, 0f, "sniper", "default_starter"), sight: "scope_low"),
            With(Item("lmg_starter", "primary", 8, 0, 0, 0f, "lmg", "default_starter"), sight: "irons"),
            With(Item("pistol", "secondary", 2, 0, 0, 0f, "sidearm", "default_starter"), sight: null),
            Item("launcher_dumb", "heavy", 4, 0, 0, 0f, "launcher", "default_starter"),
            Item("launcher_guided", "heavy", 8, 10, 6000, 0.8f, "launcher"),
            Item("first_aid", "gear", 6, 0, 0, 0f, "heal_self", "default_starter"),
            Item("medkit", "gear", 10, 3, 500, 0.3f, "medkit", "revive"),
            Item("repairkit", "gear", 10, 0, 0, 0f, "repair"),
            Item("frag", "gear", 4, 0, 0, 0f, "frag"),
            Item("smoke", "gear", 2, 0, 0, 0f, "smoke"),
            Item("flash", "gear", 5, 5, 2000, 0.4f, "flash"),
            Item("claymore", "gear", 8, 12, 4000, 0.9f, "mine_ap"),
            Item("at_mine", "gear", 6, 7, 3000, 0.6f, "mine_at"),
            Item("sensor", "gear", 2, 6, 1400, 0.4f, "sensor"),
            Item("armor_light", "armor", 2, 0, 0, 0f, "armor_light", "default_starter"),
            Item("armor_med", "armor", 6, 0, 0, 0f, "armor_med", "default_starter"),
            Item("armor_heavy", "armor", 10, 0, 0, 0f, "armor_heavy", "default_starter"),
            Item("armor_med_plus", "armor", 8, 9, 5000, 0.6f, "armor_med"),
            Child(Item("irons", "primary_sight", 0, 0, 0, 0f, "default_starter"), allGuns),
            Child(Item("reddot", "primary_sight", 1, 3, 1500, 0.3f, "optic_short"), ["rifle_starter", "rifle_pro", "shotgun_a", "lmg_starter"], group: "reddot"),
            Child(Item("reddot_smg", "primary_sight", 1, 3, 1500, 0.3f, "optic_short"), ["smg_a"], group: "reddot"),
            Child(Item("acog", "primary_sight", 2, 5, 2000, 0.5f, "optic_mid"), rifles),
            Child(Item("scope_low", "primary_sight", 3, 0, 0, 0f, "optic_long", "default_starter"), ["sniper_starter"]),
            Child(Item("scope_high", "primary_sight", 4, 9, 4000, 0.8f, "optic_long"), ["sniper_starter"]),
            Child(Item("suppressor", "primary_muzzle", 2, 4, 2500, 0.5f, "suppressor"), ["rifle_starter", "rifle_pro", "smg_a", "sniper_starter"]),
            Child(Item("foregrip", "primary_underbarrel", 1, 2, 800, 0.2f, "foregrip"), ["rifle_starter", "rifle_pro", "smg_a", "lmg_starter"]),
            Child(Item("bipod", "primary_underbarrel", 1, 3, 600, 0.2f, "bipod"), ["sniper_starter", "lmg_starter"]),
            Child(Item("extmag", "primary_mag", 1, 6, 1800, 0.4f, "ext_mag"), ["rifle_starter", "rifle_pro", "smg_a", "lmg_starter"]),
            Child(Item("outfit_light", "outfit", 0, 0, 0, 0f, "default_starter"), ["armor_light"]),
            Child(Item("outfit_med", "outfit", 0, 0, 0, 0f, "default_starter"), ["armor_med", "armor_med_plus"]),
            Child(Item("outfit_med_dark", "outfit", 0, 0, 0, 0.2f, "tactical", "camo_dark"), ["armor_med", "armor_med_plus"]),
            Child(Item("outfit_med_bright", "outfit", 0, 4, 0, 0.3f, "flashy", "camo_bright"), ["armor_med", "armor_med_plus"]),
            Child(Item("outfit_heavy", "outfit", 0, 0, 0, 0f, "default_starter"), ["armor_heavy"]),
            Child(Item("cap", "headgear", 0, 0, 0, 0f, "goofy"), ["armor_light"]),
            Child(Item("helmet", "headgear", 0, 0, 0, 0f, "tactical"), ["armor_med", "armor_med_plus", "armor_heavy"]),
            Child(Item("skull_mask", "headgear", 0, 10, 0, 0.5f, "edgy"), null),
            Skill("skill_revive", 2, 0, null, "perk_revive"),
            Skill("skill_reload", 1, 0, null, "perk_reload"),
            Skill("skill_reload2", 2, 5, "skill_reload", "perk_reload"),
            Skill("skill_sprint", 1, 0, null, "perk_speed"),
            Skill("skill_repair", 2, 0, null, "perk_repair"),
        ];
        for (int i = 0; i < 5; i++)
            c.Add(Item($"head:{i}", "head", 0, 0, 0, 0f));
        for (int i = 0; i < 3; i++)
            c.Add(Item($"voice:{i}", "voice", 0, 0, 0, 0f));
        return new LoadoutRulesSpec
        {
            SlotCount = 5,
            Budget = 34,
            CurrencyName = "points",
            Categories =
            [
                Cat("primary", LoadoutRoles.Primary, 1, 1), Cat("secondary", LoadoutRoles.Secondary, 0, 1), Cat("heavy", LoadoutRoles.Heavy, 0, 1),
                Cat("gear", LoadoutRoles.Equipment, 0, 2), Cat("armor", LoadoutRoles.Armor, 1, 1),
                Cat("primary_sight", LoadoutRoles.Attachment, 0, 1, "primary", "sight"), Cat("primary_muzzle", LoadoutRoles.Attachment, 0, 1, "primary", "muzzle"),
                Cat("primary_underbarrel", LoadoutRoles.Attachment, 0, 1, "primary", "underbarrel"), Cat("primary_mag", LoadoutRoles.Attachment, 0, 1, "primary", "magazine"),
                Cat("outfit", LoadoutRoles.Outfit, 1, 1, "armor", "other"), Cat("headgear", LoadoutRoles.Headgear, 0, 1, "armor", "other"),
                Cat("head", LoadoutRoles.Head, 1, 1, profile: true), Cat("voice", LoadoutRoles.Voice, 1, 1, profile: true),
                Cat("skill", LoadoutRoles.Skill, 0, 99),
            ],
            Catalog = c,
        };
    }

    /// <summary>
    /// A one-per-category game: a primary, a secondary, two attachments, three
    /// perks, two gear; emblems, calling cards and a camo by award and use.
    /// With <paramref name="budget"/> it is a "pick" game: each item costs points.
    /// </summary>
    public static LoadoutRulesSpec ClassSlots(int? budget = null)
    {
        int Cost(int c) => budget is null ? 0 : c;
        string[] guns = ["carbine", "smg_b", "marksman"];
        List<CatalogItemSpec> c =
        [
            Item("carbine", "primary", Cost(1), 0, 0, 0f, "assault", "default_starter"),
            Item("smg_b", "primary", Cost(1), 0, 0, 0.1f, "smg"),
            Item("marksman", "primary", Cost(1), 4, 0, 0.5f, "sniper"),
            Item("handgun", "secondary", Cost(1), 0, 0, 0f, "sidearm", "default_starter"),
            Item("launcher_b", "secondary", Cost(1), 3, 0, 0.4f, "launcher"),
            Child(Item("red_dot_b", "attachment", Cost(2), 0, 0, 0.2f, "optic_short"), guns, exclusive: "optic"),
            Child(Item("holo_b", "attachment", Cost(2), 6, 0, 0.5f, "optic_short"), guns, exclusive: "optic"),
            Child(Item("long_scope_b", "attachment", Cost(2), 0, 0, 0.4f, "optic_long"), ["marksman"], exclusive: "optic"),
            Child(Item("silencer_b", "attachment", Cost(2), 0, 0, 0.5f, "suppressor"), guns),
            Child(Item("grip_b", "attachment", Cost(1), 0, 0, 0.2f, "foregrip"), guns),
            Child(Item("drum_b", "attachment", Cost(1), 0, 0, 0.3f, "ext_mag"), guns),
            Item("perk_quiet", "perk", Cost(1), 0, 0, 0.3f, "perk_stealth"),
            Item("perk_fast", "perk", Cost(1), 0, 0, 0.2f, "perk_speed"),
            Item("perk_hands", "perk", Cost(1), 0, 0, 0.2f, "perk_reload"),
            Item("perk_steady", "perk", Cost(1), 2, 0, 0.3f, "perk_stability"),
            Item("perk_boom", "perk", Cost(1), 0, 0, 0.2f, "perk_explosive"),
            Item("grenade_b", "gear", Cost(1), 0, 0, 0f, "frag"),
            Item("smoke_b", "gear", Cost(1), 0, 0, 0f, "smoke"),
            Item("stun_b", "gear", Cost(1), 3, 0, 0.3f, "flash"),
            Item("emblem_star", "emblem", 0, 0, 0, 0f, "default_starter"),
            Item("emblem_skull", "emblem", 0, 3, 0, 0.4f, "edgy"),
            Item("emblem_clown", "emblem", 0, 2, 0, 0.3f, "goofy"),
            Item("card_plain", "calling_card", 0, 0, 0, 0f, "default_starter"),
            Item("icon_basic", "icon", 0, 0, 0, 0f, "default_starter"),
            Item("icon_eagle", "icon", 0, 5, 0, 0.5f, "tactical", "rare"),
            Item("camo_none", "weapon_camo", 0, 0, 0, 0f, "default_starter"),
        ];
        // Use to unlock: the silencer after 10 kills with the carbine; the medal's calling card and the gold camo by award.
        c.First(i => i.Id == "silencer_b").UnlockUsage = new UsageGateSpec { TargetId = "carbine", Metric = "kills", Threshold = 10 };
        c.Add(new CatalogItemSpec { Id = "card_medal", Categories = ["calling_card"], RequiredAwards = ["medal_marksman"], PowerTier = 0.9f, Tags = ["prestige", "rare", "flashy"], Label = "medal card" });
        c.Add(new CatalogItemSpec { Id = "camo_gold", Categories = ["weapon_camo"], RequiredAwards = ["medal_marksman"], PowerTier = 1f, Tags = ["prestige", "flashy", "camo_bright"], Label = "gold camo" });
        for (int i = 0; i < 4; i++)
            c.Add(Item($"head:{i}", "head", 0, 0, 0, 0f));
        for (int i = 0; i < 2; i++)
            c.Add(Item($"voice:{i}", "voice", 0, 0, 0, 0f));
        return new LoadoutRulesSpec
        {
            SlotCount = 3,
            Budget = budget,
            Categories =
            [
                Cat("primary", LoadoutRoles.Primary, 1, 1), Cat("secondary", LoadoutRoles.Secondary, budget is null ? 1 : 0, 1),
                Cat("attachment", LoadoutRoles.Attachment, 0, 2, "primary", "other"),
                Cat("perk", LoadoutRoles.Perk, 0, 3), Cat("gear", LoadoutRoles.Equipment, 0, 2),
                Cat("weapon_camo", LoadoutRoles.WeaponCamo, 0, 1, "primary", "other"),
                Cat("head", LoadoutRoles.Head, 1, 1, profile: true), Cat("voice", LoadoutRoles.Voice, 1, 1, profile: true),
                Cat("emblem", LoadoutRoles.Emblem, 1, 1, profile: true), Cat("calling_card", LoadoutRoles.CallingCard, 1, 1, profile: true),
                Cat("icon", LoadoutRoles.Icon, 1, 1, profile: true),
            ],
            Catalog = c,
        };
    }

    private static CatalogItemSpec With(CatalogItemSpec gun, string? sight)
    {
        if (sight is not null)
            gun.RequiredChildren = new Dictionary<string, string> { ["primary_sight"] = sight };
        return gun;
    }

    private static CatalogItemSpec Child(CatalogItemSpec item, string[]? parents, string? group = null, string? exclusive = null)
    {
        item.CompatibleParents = parents is null ? null : [.. parents];
        item.PurchaseGroup = group;
        item.ExclusiveGroup = exclusive;
        return item;
    }

    private static CatalogItemSpec Skill(string id, int points, int level, string? prereq, params string[] tags) => new()
    {
        Id = id, Categories = ["skill"], SkillPointCost = points, UnlockLevel = level, PrereqIds = prereq is null ? null : [prereq], Tags = [.. tags], Label = id,
    };

    /// <summary>
    /// A stand-in game server's player database for one game: it owns every
    /// soldier's record (level, currency, skill points, owned, usage, awards,
    /// loadouts, profile), answers with a <see cref="LoadoutStateMessage"/>,
    /// applies a <see cref="LoadoutUpdateMessage"/> under the rules (refusing
    /// what is not allowed) and awards a match's results.
    /// </summary>
    public sealed class StandInServer(LoadoutRulesSpec rules, int levelEvery = 400, float currencyPerXp = 1.5f)
    {
        private readonly LoadoutCatalog _catalog = new(rules);

        public sealed class Record
        {
            public int Team;
            public int Level = 1;
            public long Xp;
            public int Currency;
            public int SkillPoints;
            public long Kills;
            public HashSet<string> Owned = new(StringComparer.Ordinal);
            public Dictionary<string, ItemUsageRecord> Usage = new(StringComparer.Ordinal);
            public HashSet<string> Awards = new(StringComparer.Ordinal);
            public List<string> Recent = [];
            public Dictionary<string, List<string>> Profile = new(StringComparer.Ordinal);
            public Dictionary<int, CustomLoadoutSpec> Loadouts = [];
            public int Preferred;
            public List<string> Refused = [];
        }

        public Dictionary<int, Record> Records { get; } = [];
        public LoadoutCatalog Catalog => _catalog;

        public Record Join(int slot, int team, int level = 1, int currency = 0, int skillPoints = 0)
        {
            Record r = new() { Team = team, Level = level, Currency = currency, SkillPoints = skillPoints, Xp = (long)(level - 1) * levelEvery };
            Records[slot] = r;
            return r;
        }

        public LoadoutStateMessage StateOf(int slot)
        {
            Record r = Records[slot];
            return new LoadoutStateMessage
            {
                Slot = slot,
                Level = r.Level,
                Currency = r.Currency,
                SkillPoints = r.SkillPoints,
                OwnedIds = [.. r.Owned.Order(StringComparer.Ordinal)],
                ItemUsage = r.Usage.Count > 0 ? new(r.Usage) : null,
                UnlockedAwards = r.Awards.Count > 0 ? [.. r.Awards] : null,
                RecentUnlocks = r.Recent.Count > 0 ? [.. r.Recent] : null,
                CareerSummary = new Dictionary<string, long> { ["kills"] = r.Kills },
                CurrentProfileSlots = r.Profile.Count > 0 ? r.Profile.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value)) : null,
                CurrentLoadouts = [.. r.Loadouts.Values.OrderBy(l => l.Index)],
            };
        }

        public LoadoutHoldings HoldingsOf(int slot) => new(_catalog, StateOf(slot), Records[slot].Team);

        /// <summary>Applies the brain's answer as a game server would: buys in order, refusing what it must; loadouts and looks only when legal.</summary>
        public void Apply(LoadoutUpdateMessage update)
        {
            Record r = Records[update.Slot];
            r.Refused.Clear();
            foreach (string id in update.BuyIds)
            {
                LoadoutHoldings h = HoldingsOf(update.Slot);
                if (_catalog.Find(id) is not { } item || !h.Buyable(item))
                {
                    r.Refused.Add(id);
                    continue;
                }
                r.Currency -= item.Price;
                r.SkillPoints -= item.SkillPointCost;
                foreach (CatalogItemSpec member in _catalog.GroupOf(item))
                    r.Owned.Add(member.Id);
                r.Owned.Add(id);
            }
            LoadoutHoldings now = HoldingsOf(update.Slot);
            if (update.ProfileSlots is { } profile)
                foreach ((string category, List<string> ids) in profile)
                    if (_catalog.Categories.TryGetValue(category, out LoadoutCategorySpec? spec) && spec.IsProfileSlot && ids.Count <= spec.Max
                        && ids.All(id => _catalog.Find(id) is { } i && i.Categories.Contains(category) && now.Usable(i)))
                        r.Profile[category] = [.. ids];
            foreach (CustomLoadoutSpec loadout in update.Loadouts)
            {
                if (loadout.Index < 0 || loadout.Index >= rules.SlotCount)
                    continue;
                if (LoadoutValidator.Validate(_catalog, loadout, now, rules.Budget).Count == 0)
                    r.Loadouts[loadout.Index] = loadout;
                else
                    r.Refused.Add("loadout:" + loadout.Index);
            }
            r.Preferred = update.PreferredSlot;
            r.Recent.Clear(); // seen
        }

        /// <summary>
        /// A match's results, awarded as a game server does: experience (and
        /// currency from it), levels, skill points, kills with the gun carried,
        /// awards by milestones; what became available goes in the recent list.
        /// </summary>
        public void EndMatch(int slot, int xp, int kills, IEnumerable<string>? awards = null)
        {
            Record r = Records[slot];
            HashSet<string> before = [.. _catalog.Items.Values.Where(HoldingsOf(slot).Usable).Select(i => i.Id)];
            HashSet<string> awardsBefore = [.. r.Awards];
            r.Xp += xp;
            r.Currency += (int)(xp * currencyPerXp);
            while (r.Xp >= (long)r.Level * levelEvery)
            {
                r.Level++;
                r.SkillPoints++;
            }
            r.Kills += kills;
            if (r.Loadouts.GetValueOrDefault(r.Preferred)?.Slots.GetValueOrDefault("primary") is [var gun, ..])
            {
                if (!r.Usage.TryGetValue(gun, out ItemUsageRecord? use))
                    r.Usage[gun] = use = new ItemUsageRecord();
                use.Kills += kills;
                use.Uses++;
            }
            foreach (string award in awards ?? [])
                r.Awards.Add(award);
            r.Recent.AddRange(r.Awards.Where(a => !awardsBefore.Contains(a)));
            r.Recent.AddRange(_catalog.Items.Values.Where(HoldingsOf(slot).Usable).Select(i => i.Id).Where(id => !before.Contains(id)));
        }
    }

    /// <summary>
    /// <c>--loadout-demo pool34|class</c>: a handful of personas of every
    /// archetype play <paramref name="matches"/> matches on the stand-in
    /// server; prints what each buys and builds.
    /// </summary>
    public static int Demo(string which, int matches, ulong seed)
    {
        LoadoutRulesSpec rules = which == "class" ? ClassSlots() : which == "pick10" ? ClassSlots(10) : Pool34();
        StandInServer server = new(rules);
        Rng rng = new(seed);
        List<(int Slot, Persona P)> players = [];
        foreach (PlayArchetype archetype in Enum.GetValues<PlayArchetype>())
        {
            for (ulong s = seed * 1000 + 1; ; s++)
            {
                Persona p = Persona.Generate(s);
                if (p.Archetype != archetype)
                    continue;
                players.Add((players.Count, p));
                server.Join(players.Count - 1, 0);
                break;
            }
        }
        for (int match = 1; match <= matches; match++)
        {
            Console.WriteLine($"match {match}");
            foreach ((int slot, Persona p) in players)
            {
                LoadoutUpdateMessage update = LoadoutMind.Plan(rules, server.StateOf(slot), p, 0);
                server.Apply(update);
                StandInServer.Record r = server.Records[slot];
                CustomLoadoutSpec? main = r.Loadouts.GetValueOrDefault(0);
                string kit = main is null ? "(none)" : string.Join(" ", main.Slots.Select(kv => $"{kv.Key}={string.Join("+", kv.Value)}"));
                Console.WriteLine($"  {p.Name,-16} {p.Archetype,-9} {p.Aesthetic,-13} L{r.Level,-2} ${r.Currency,-6} bought [{string.Join(",", update.BuyIds)}]{(r.Refused.Count > 0 ? $" refused [{string.Join(",", r.Refused)}]" : "")}");
                Console.WriteLine($"      slot 0 ({LoadoutValidator.CostOf(server.Catalog, main ?? new CustomLoadoutSpec())} pts): {kit}");
                server.EndMatch(slot, 300 + rng.NextInt(700), rng.NextInt(12), match >= 3 && rng.NextFloat() < 0.4f ? ["medal_marksman"] : null);
            }
        }
        return 0;
    }
}
