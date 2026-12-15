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
    public static LoadoutUpdateMessage Plan(LoadoutRulesSpec rules, LoadoutStateMessage state, Persona persona, int team, LoadoutTuning? tuning = null)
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
            PreferredSlot = 0,
        };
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
