using BotBrain.Protocol;

namespace BotBrain.Core.Loadouts;

/// <summary>
/// The player's mind between matches (spec 5.4): given the game's rules and
/// the soldier the game server keeps, decide what to buy, which face and
/// emblem to wear and how to build each custom loadout slot. Slot 0 is the
/// player's signature build; the others are situational builds the player's
/// own gear allows (support, anti-vehicle, long range, close quarters,
/// assault), in the order this player leans to them. Nothing is stored: the
/// answer comes from the rules and this state alone.
/// </summary>
public static class LoadoutMind
{
    public static LoadoutUpdateMessage Plan(LoadoutRulesSpec rules, LoadoutStateMessage state, Persona persona, int team, LoadoutTuning? tuning = null,
        GrindFocus grind = GrindFocus.None, string? grindTag = null)
    {
        tuning ??= new LoadoutTuning();
        LoadoutCatalog catalog = new(rules);
        LoadoutHoldings holdings = new(catalog, state, team);
        LoadoutScorer scorer = new(persona, tuning, holdings);

        PurchasePlanner.Result shopping = PurchasePlanner.Plan(catalog, holdings, scorer, tuning, Leanings(scorer).Take(2).ToList());
        Dictionary<string, List<string>> profile = ProfileCosmeticPlanner.Plan(catalog, holdings, scorer, state, tuning);

        int? budget = state.BudgetOverride ?? rules.Budget;
        HashSet<string> recent = new(state.RecentUnlocks ?? [], StringComparer.Ordinal);
        // What is new to this player now: just earned, or just bought (with its purchase group).
        HashSet<string> fresh = new(recent.Concat(holdings.Owned.Except(state.OwnedIds)), StringComparer.Ordinal);
        // A salt that changes from match to match (level, money, what is owned) so boredom is not rolled the same way forever.
        ulong salt = (ulong)state.Level * 0x9E3779B97F4A7C15UL ^ (ulong)state.Currency * 0xBF58476D1CE4E5B9UL ^ (ulong)state.OwnedIds.Count;

        List<string> themes = ThemesFor(scorer, catalog, holdings);
        List<CustomLoadoutSpec> loadouts = [];
        int slots = Math.Max(1, rules.SlotCount);
        int themeCursor = 0;
        for (int index = 0; index < slots; index++)
        {
            CustomLoadoutSpec? current = state.CurrentLoadouts.FirstOrDefault(l => l.Index == index);
            LoadoutPlanner.Build? build = null;
            string theme = index == 0 ? "signature" : themes.Count > 0 ? themes[themeCursor % themes.Count] : "signature";
            for (int attempt = 0; attempt < Math.Max(1, themes.Count + 1); attempt++)
            {
                build = LoadoutPlanner.Plan(catalog, holdings, scorer, tuning, index, theme, budget, current, recent, salt, fresh);
                if (build is null || build.Kept || index == 0 || !loadouts.Any(l => LoadoutPlanner.SameGear(catalog, l, build.Loadout)))
                    break;
                // The same gear as a slot already built: try the next situation this player plays.
                themeCursor++;
                theme = themes.Count > 0 ? themes[themeCursor % themes.Count] : "signature";
            }
            // Still a copy of another slot: a player keeps the different kit already saved there, if it works.
            if (build is { Kept: false } && index > 0 && loadouts.Any(l => LoadoutPlanner.SameGear(catalog, l, build.Loadout))
                && current is not null && current.Slots.Values.Any(v => v.Count > 0)
                && LoadoutValidator.Validate(catalog, current, holdings, budget).Count == 0
                && !loadouts.Any(l => LoadoutPlanner.SameGear(catalog, l, current)))
                build = new LoadoutPlanner.Build(new CustomLoadoutSpec { Index = index, Slots = LoadoutPlanner.Copy(current.Slots), Label = current.Label }, 0, theme, Kept: true);
            if (index > 0)
                themeCursor++;
            if (build is null)
                continue; // nothing legal to build: the body keeps what it has in this slot
            build.Loadout.Index = index;
            loadouts.Add(build.Loadout);
        }

        return new LoadoutUpdateMessage
        {
            Slot = state.Slot,
            BuyIds = shopping.Buys,
            Upgrades = shopping.Upgrades.Count > 0 ? shopping.Upgrades : null,
            ProfileSlots = profile.Count > 0 ? profile : null,
            Loadouts = loadouts,
            PreferredSlot = GrindSlot(catalog, loadouts, grind, persona, salt, tuning, grindTag),
        };
    }

    /// <summary>What a self-set challenge wants in hand, by item tag [guess].</summary>
    public static readonly IReadOnlyDictionary<GrindFocus, IReadOnlyDictionary<string, float>> GrindWants = new Dictionary<GrindFocus, IReadOnlyDictionary<string, float>>
    {
        [GrindFocus.Medic] = new Dictionary<string, float>(StringComparer.Ordinal) { ["medkit"] = 1.2f, ["revive"] = 1.0f, ["perk_revive"] = 0.8f, ["heal_self"] = 0.3f },
        [GrindFocus.Repair] = new Dictionary<string, float>(StringComparer.Ordinal) { ["repair"] = 1.2f, ["perk_repair"] = 0.8f, ["mine_at"] = 0.3f },
        [GrindFocus.Explosives] = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["frag"] = 1.0f, ["launcher"] = 1.0f, ["mine_ap"] = 0.8f, ["mine_at"] = 0.8f, ["perk_explosive"] = 0.8f, ["underbarrel_gl"] = 0.6f, ["gas"] = 0.4f,
        },
    };

    /// <summary>
    /// What a grind wants in hand: a weapon grind its weapon's tag, an
    /// explosives grind its launcher, grenades or mines, a long shot or a
    /// headshot a scoped rifle; the table above for the rest [guess].
    /// </summary>
    public static IReadOnlyDictionary<string, float>? WantsFor(GrindFocus grind, string? tag) => (grind, tag) switch
    {
        (GrindFocus.Weapon, { } t) => new Dictionary<string, float>(StringComparer.Ordinal) { [t] = 1.2f },
        (GrindFocus.Explosives, "mines") => new Dictionary<string, float>(StringComparer.Ordinal) { ["mine_ap"] = 1.0f, ["mine_at"] = 1.0f },
        (GrindFocus.Explosives, { } t) => new Dictionary<string, float>(StringComparer.Ordinal) { [t] = 1.2f },
        (GrindFocus.LongRange or GrindFocus.Headshots, _) => new Dictionary<string, float>(StringComparer.Ordinal) { ["sniper"] = 1.0f, ["optic_long"] = 0.8f, ["optic_mid"] = 0.4f },
        _ => GrindWants.GetValueOrDefault(grind),
    };

    /// <summary>
    /// The slot a player opens the match on. Normally the signature (0); a
    /// player grinding a challenge tonight picks, most nights, the slot
    /// already built that serves the grind best, when it serves it better than
    /// the signature. A hint only: no slot is rebuilt for it, so stickiness
    /// and legality are what they were, and the body may ignore it.
    /// </summary>
    public static int GrindSlot(LoadoutCatalog catalog, IReadOnlyList<CustomLoadoutSpec> loadouts, GrindFocus grind, Persona persona, ulong salt, LoadoutTuning tuning,
        string? grindTag = null)
    {
        if (grind == GrindFocus.None || WantsFor(grind, grindTag) is not { } wants || loadouts.Count < 2)
            return 0;
        if (PersonaHash.Unit(persona.Seed, "loadout_grind_slot", unchecked((int)salt) ^ (int)grind) >= tuning.GrindSlotChance)
            return 0;
        float Serves(CustomLoadoutSpec l)
        {
            float total = 0;
            foreach (string id in l.Slots.Values.SelectMany(v => v))
            {
                if (catalog.Items.TryGetValue(id, out CatalogItemSpec? item))
                    total += item.Tags.Select(t => wants.GetValueOrDefault(t)).DefaultIfEmpty(0f).Max();
            }
            return total;
        }
        float signature = loadouts.Where(l => l.Index == 0).Select(Serves).DefaultIfEmpty(0f).First();
        int best = 0;
        float bestServes = signature;
        foreach (CustomLoadoutSpec l in loadouts)
        {
            float s = Serves(l);
            if (l.Index != 0 && s > bestServes + 0.05f)
                (best, bestServes) = (l.Index, s);
        }
        return best;
    }

    /// <summary>
    /// The situational builds this player would make, most liked first: each
    /// theme's appeal is how much the player wants its kinds of gear, and it
    /// is offered only when the player can use something it needs.
    /// </summary>
    public static List<string> ThemesFor(LoadoutScorer scorer, LoadoutCatalog catalog, LoadoutHoldings holdings)
    {
        HashSet<string> tags = new(catalog.Items.Values.Where(holdings.Usable).SelectMany(i => i.Tags), StringComparer.Ordinal);
        return [.. Leanings(scorer).Where(t => LoadoutScorer.ThemeKeys[t].Any(tags.Contains))];
    }

    /// <summary>Every situational build, most liked first, whatever the player owns.</summary>
    public static IEnumerable<string> Leanings(LoadoutScorer scorer) => LoadoutScorer.Themes
        .Select(t => (t.Key, Appeal: t.Value.Sum(w => w.Value * scorer.TagWeight(w.Key))
            + PersonaHash.Float(scorer.Persona.Seed, "loadout_theme:" + t.Key, -0.2f, 0.2f)))
        .OrderByDescending(t => t.Appeal)
        .ThenBy(t => t.Key, StringComparer.Ordinal)
        .Select(t => t.Key);
}
