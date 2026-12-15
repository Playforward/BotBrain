using BotBrain.Protocol;

namespace BotBrain.Core.Loadouts;

/// <summary>
/// Builds one custom loadout from what the player can use, for pure slot
/// games and point-budget games alike:
/// <list type="number">
/// <item>Top-level categories (gun, sidearm, heavy, gear, armour, perks):
/// each category's best few items (plus the cheapest, and "none" where the
/// category may be dropped) are tried together, so a tight budget is spent
/// the way people spend it — a medic drops heavy armour or the heavy weapon
/// to carry the medkit, a flanker drops the sidearm for a suppressor and a
/// sight.</item>
/// <item>Children (attachments, an outfit over the armour): each parent's
/// required child is filled first (its default, or a better one that fits),
/// then the rest of the budget goes to the attachments worth it.</item>
/// <item>Stickiness: a saved, legal loadout is kept unless the new one is
/// clearly better (<see cref="LoadoutTuning.StickinessMargin"/>) or boredom
/// strikes.</item>
/// </list>
/// Every build is checked with <see cref="LoadoutValidator"/>.
/// </summary>
public static class LoadoutPlanner
{
    public sealed record Build(CustomLoadoutSpec Loadout, float Utility, string Theme, bool Kept);

    private const int MaxCombos = 12, MaxSubsetPool = 6;

    private sealed record Option(CatalogItemSpec[] Items, int Cost, int ChildCost, float Utility);

    public static Build? Plan(LoadoutCatalog catalog, LoadoutHoldings holdings, LoadoutScorer scorer, LoadoutTuning tuning,
        int index, string theme, int? budget, CustomLoadoutSpec? current, IReadOnlyCollection<string>? recent, ulong rollSalt,
        IReadOnlyCollection<string>? fresh = null)
    {
        IReadOnlyDictionary<string, float>? wants = LoadoutScorer.Themes.GetValueOrDefault(theme);
        Build? built = Construct(catalog, holdings, scorer, tuning, index, theme, wants, budget, current, recent);

        // Keep a saved loadout that still works unless the new one is clearly better, or boredom strikes.
        if (current is not null && current.Slots.Values.Any(v => v.Count > 0)
            && LoadoutValidator.Validate(catalog, current, holdings, budget).Count == 0)
        {
            float kept = Evaluate(catalog, scorer, current, wants, recent);
            bool bored = PersonaHash.Unit(scorer.Persona.Seed, "loadout_boredom", unchecked((int)rollSalt) ^ index) < tuning.BoredomChance;
            // Something just bought or earned goes straight on: nobody buys a gun to leave it in the locker.
            bool showsNew = built is not null && fresh is { Count: > 0 }
                && built.Loadout.Slots.Values.SelectMany(v => v).Any(id => fresh.Contains(id) && !current.Slots.Values.Any(c => c.Contains(id)))
                && built.Utility > kept;
            if (built is null || (!bored && !showsNew && built.Utility < kept * (1f + tuning.StickinessMargin)) || SameItems(built.Loadout, current))
                return new Build(new CustomLoadoutSpec { Index = index, Slots = Copy(current.Slots), Label = current.Label }, kept, theme, Kept: true);
        }
        return built;
    }

    /// <summary>The value of a whole loadout to this player, as the builder counts it.</summary>
    public static float Evaluate(LoadoutCatalog catalog, LoadoutScorer scorer, CustomLoadoutSpec loadout,
        IReadOnlyDictionary<string, float>? wants, IReadOnlyCollection<string>? recent)
    {
        float total = 0;
        foreach ((string categoryId, List<string> ids) in loadout.Slots)
        {
            if (!catalog.Categories.TryGetValue(categoryId, out LoadoutCategorySpec? category))
                continue;
            foreach (string id in ids)
                if (catalog.Find(id) is { } item)
                    total += Worth(category, item, scorer, wants, recent);
        }
        return total;
    }

    private static float Worth(LoadoutCategorySpec category, CatalogItemSpec item, LoadoutScorer scorer,
        IReadOnlyDictionary<string, float>? wants, IReadOnlyCollection<string>? recent) =>
        LoadoutRoles.IsCosmetic(category.Role)
            ? 0.05f * MathF.Max(0, scorer.Look(item, recent))
            : LoadoutScorer.RoleWeight(category) * scorer.Score(item, wants);

    private static Build? Construct(LoadoutCatalog catalog, LoadoutHoldings holdings, LoadoutScorer scorer, LoadoutTuning tuning,
        int index, string theme, IReadOnlyDictionary<string, float>? wants, int? budget, CustomLoadoutSpec? current, IReadOnlyCollection<string>? recent)
    {
        List<LoadoutCategorySpec> tops = [.. catalog.LoadoutCategories.Where(c => c.ParentCategory is null)];
        List<LoadoutCategorySpec> children = [.. catalog.LoadoutCategories.Where(c => c.ParentCategory is not null)];

        List<List<Option>> options = [];
        foreach (LoadoutCategorySpec category in tops)
        {
            List<Option> forCategory = OptionsFor(catalog, holdings, scorer, tuning, category, wants, current, recent);
            if (forCategory.Count == 0)
                return null; // a mandatory category with nothing usable: no loadout can be built
            options.Add(forCategory);
        }

        // The best few top-level combinations within the budget (child costs estimated).
        List<(Option[] Picks, float Utility, int Cost)> best = [];
        float[] bestRest = new float[options.Count + 1];
        for (int i = options.Count - 1; i >= 0; i--)
            bestRest[i] = bestRest[i + 1] + options[i].Max(o => o.Utility);
        Option[] picks = new Option[options.Count];
        HashSet<string> exclusive = new(StringComparer.Ordinal);
        void Search(int depth, float utility, int cost)
        {
            if (best.Count >= MaxCombos && utility + bestRest[depth] <= best[^1].Utility)
                return;
            if (depth == options.Count)
            {
                best.Add(([.. picks], utility, cost));
                best.Sort((a, b) => b.Utility.CompareTo(a.Utility));
                if (best.Count > MaxCombos)
                    best.RemoveAt(best.Count - 1);
                return;
            }
            foreach (Option option in options[depth])
            {
                int next = cost + option.Cost + option.ChildCost;
                if (budget is { } pool && next > pool)
                    continue;
                if (option.Items.Any(i => !string.IsNullOrEmpty(i.ExclusiveGroup) && exclusive.Contains(i.ExclusiveGroup)))
                    continue;
                foreach (CatalogItemSpec i in option.Items)
                    if (!string.IsNullOrEmpty(i.ExclusiveGroup))
                        exclusive.Add(i.ExclusiveGroup);
                picks[depth] = option;
                Search(depth + 1, utility + option.Utility, next);
                foreach (CatalogItemSpec i in option.Items)
                    if (!string.IsNullOrEmpty(i.ExclusiveGroup))
                        exclusive.Remove(i.ExclusiveGroup);
            }
        }
        Search(0, 0, 0);

        // Budget relief: each good combination also with one category dropped, stepped down to its cheapest,
        // or holding one item fewer — so attachments can win the points a sidearm or heavy armour would take.
        List<(Option[] Picks, float Utility)> candidates = [.. best.Select(b => (b.Picks, b.Utility))];
        HashSet<string> seen = new(candidates.Select(c => Key(c.Picks)), StringComparer.Ordinal);
        foreach ((Option[] combo, float _, int _) in best)
            for (int i = 0; i < combo.Length; i++)
            {
                Option current0 = combo[i];
                IEnumerable<Option> steps = options[i].Where(o => o.Cost + o.ChildCost < current0.Cost + current0.ChildCost
                        && (o.Items.Length == 0 || o.Items.Length == current0.Items.Length - 1 || o == options[i].MinBy(x => x.Cost + x.ChildCost)))
                    .GroupBy(o => o.Items.Length).Select(g => g.First());
                foreach (Option step in steps)
                {
                    Option[] variant = [.. combo];
                    variant[i] = step;
                    if (variant.SelectMany(o => o.Items).Select(x => x.ExclusiveGroup).Where(g => !string.IsNullOrEmpty(g)).GroupBy(g => g).Any(g => g.Count() > 1))
                        continue;
                    if (seen.Add(Key(variant)))
                        candidates.Add((variant, variant.Sum(o => o.Utility)));
                }
            }

        Build? chosen = null;
        Dictionary<string, List<(CatalogItemSpec Item, float Worth)>> fitCache = new(StringComparer.Ordinal);
        foreach ((Option[] combo, float utility) in candidates)
        {
            Dictionary<string, List<CatalogItemSpec>> slots = new(StringComparer.Ordinal);
            for (int i = 0; i < tops.Count; i++)
                slots[tops[i].Id] = [.. combo[i].Items];
            int spent = combo.Sum(o => o.Cost);
            float total = utility;
            if (!FillChildren(catalog, holdings, scorer, wants, children, slots, budget, ref spent, ref total, current, recent, fitCache))
                continue;
            CustomLoadoutSpec loadout = new() { Index = index, Label = theme };
            foreach ((string category, List<CatalogItemSpec> items) in slots)
                if (items.Count > 0)
                    loadout.Slots[category] = [.. items.Select(i => i.Id)];
            if (LoadoutValidator.Validate(catalog, loadout, holdings, budget).Count != 0)
                continue;
            if (chosen is null || total > chosen.Utility)
                chosen = new Build(loadout, total, theme, Kept: false);
        }
        return chosen;
    }

    private static List<Option> OptionsFor(LoadoutCatalog catalog, LoadoutHoldings holdings, LoadoutScorer scorer, LoadoutTuning tuning,
        LoadoutCategorySpec category, IReadOnlyDictionary<string, float>? wants, CustomLoadoutSpec? current, IReadOnlyCollection<string>? recent)
    {
        List<(CatalogItemSpec Item, float Utility)> usable = [.. catalog.InCategory(category.Id)
            .Where(holdings.Usable)
            .Select(i => (i, Worth(category, i, scorer, wants, recent)))
            .OrderByDescending(x => x.Item2)
            .ThenBy(x => x.i.Id, StringComparer.Ordinal)];
        List<(CatalogItemSpec Item, float Utility)> pool = [.. usable.Take(Math.Max(1, tuning.TopCandidates))];
        foreach (var cheap in usable.OrderBy(x => x.Item.BudgetCost).ThenByDescending(x => x.Utility).Take(2))
            if (!pool.Any(p => p.Item.Id == cheap.Item.Id))
                pool.Add(cheap);
        if (current?.Slots.GetValueOrDefault(category.Id) is { } saved)
            foreach (var mine in usable.Where(u => saved.Contains(u.Item.Id)))
                if (!pool.Any(p => p.Item.Id == mine.Item.Id))
                    pool.Add(mine);
        if (pool.Count > MaxSubsetPool)
            pool = pool.Take(MaxSubsetPool).ToList();

        List<Option> options = [];
        int max = Math.Min(category.Max, 3);
        if (category.Min == 0)
            options.Add(new Option([], 0, 0, 0));
        int n = pool.Count;
        for (int mask = 1; mask < 1 << n; mask++)
        {
            int count = System.Numerics.BitOperations.PopCount((uint)mask);
            if (count < Math.Max(1, category.Min) || count > max)
                continue;
            List<CatalogItemSpec> items = [];
            float utility = 0;
            for (int b = 0; b < n; b++)
                if ((mask & (1 << b)) != 0)
                {
                    items.Add(pool[b].Item);
                    utility += pool[b].Utility;
                }
            int cost = items.Sum(i => i.BudgetCost);
            int childCost = items.Sum(i => RequiredChildCost(catalog, holdings, i));
            options.Add(new Option([.. items], cost, childCost, utility));
        }
        options.Sort((a, b) => b.Utility.CompareTo(a.Utility));
        return options;
    }

    /// <summary>The least a parent's required children can cost (0 when it requires none or nothing fits).</summary>
    private static int RequiredChildCost(LoadoutCatalog catalog, LoadoutHoldings holdings, CatalogItemSpec parent)
    {
        if (parent.RequiredChildren is not { Count: > 0 } required)
            return 0;
        int total = 0;
        foreach ((string childCategory, string _) in required)
        {
            int cheapest = catalog.InCategory(childCategory)
                .Where(c => holdings.Usable(c) && (c.CompatibleParents is null || c.CompatibleParents.Contains(parent.Id)))
                .Select(c => c.BudgetCost).DefaultIfEmpty(0).Min();
            total += cheapest;
        }
        return total;
    }

    private static bool FillChildren(LoadoutCatalog catalog, LoadoutHoldings holdings, LoadoutScorer scorer, IReadOnlyDictionary<string, float>? wants,
        List<LoadoutCategorySpec> children, Dictionary<string, List<CatalogItemSpec>> slots, int? budget, ref int spent, ref float total,
        CustomLoadoutSpec? current, IReadOnlyCollection<string>? recent, Dictionary<string, List<(CatalogItemSpec Item, float Worth)>> fitCache)
    {
        HashSet<string> exclusive = new(slots.Values.SelectMany(v => v).Select(i => i.ExclusiveGroup).OfType<string>().Where(g => g.Length > 0), StringComparer.Ordinal);
        int left = budget is { } pool ? pool - spent : int.MaxValue;

        // Children in an order where a parent is decided before its children (an attachment on an attachment).
        List<LoadoutCategorySpec> order = [];
        HashSet<string> decided = new(slots.Keys, StringComparer.Ordinal);
        List<LoadoutCategorySpec> waiting = [.. children];
        while (waiting.Count > 0)
        {
            int before = waiting.Count;
            foreach (LoadoutCategorySpec c in waiting.ToList())
                if (decided.Contains(c.ParentCategory!))
                {
                    order.Add(c);
                    decided.Add(c.Id);
                    waiting.Remove(c);
                }
            if (waiting.Count == before)
                break; // a parent that is no category: those children stay empty
        }

        Dictionary<string, List<(CatalogItemSpec Item, float Worth)>> fits = new(StringComparer.Ordinal);
        foreach (LoadoutCategorySpec category in order)
        {
            slots[category.Id] = [];
            List<CatalogItemSpec> parents = slots.GetValueOrDefault(category.ParentCategory!) ?? [];
            if (parents.Count == 0)
            {
                fits[category.Id] = [];
                continue;
            }
            List<string> saved = current?.Slots.GetValueOrDefault(category.Id) ?? [];
            string cacheKey = category.Id + "|" + string.Join(",", parents.Select(p => p.Id));
            if (fitCache.TryGetValue(cacheKey, out List<(CatalogItemSpec Item, float Worth)>? cached))
            {
                fits[category.Id] = cached;
                continue;
            }
            fits[category.Id] = fitCache[cacheKey] = [.. catalog.InCategory(category.Id)
                .Where(c => holdings.Usable(c) && (c.CompatibleParents is null || parents.Any(p => c.CompatibleParents.Contains(p.Id))))
                .Select(c => (c, Worth(category, c, scorer, wants, recent)
                    // the look a player has chosen stays while it still fits
                    + (LoadoutRoles.IsCosmetic(category.Role) && saved.Contains(c.Id) ? 0.08f : 0f)))
                .OrderByDescending(x => x.Item2).ThenBy(x => x.c.Id, StringComparer.Ordinal)];
        }

        // 1. What must be there: a parent's required child, or a category's minimum, at the least cost (its default first).
        foreach (LoadoutCategorySpec category in order)
        {
            List<CatalogItemSpec> parents = slots.GetValueOrDefault(category.ParentCategory!) ?? [];
            if (parents.Count == 0)
                continue;
            string? preferred = parents.Select(p => p.RequiredChildren?.GetValueOrDefault(category.Id)).FirstOrDefault(d => d is not null);
            int need = Math.Max(category.Min, preferred is not null ? 1 : 0);
            List<(CatalogItemSpec Item, float Worth)> candidates = fits[category.Id];
            while (slots[category.Id].Count < need)
            {
                (CatalogItemSpec Item, float Worth)? pick = candidates
                    .Where(c => !slots[category.Id].Contains(c.Item) && c.Item.BudgetCost <= left && Free(c.Item, exclusive))
                    .OrderBy(c => LoadoutRoles.IsCosmetic(category.Role) ? 0 : c.Item.BudgetCost)
                    .ThenByDescending(c => c.Item.Id == preferred ? 1 : 0)
                    .ThenByDescending(c => c.Worth)
                    .Cast<(CatalogItemSpec, float)?>()
                    .FirstOrDefault();
                if (pick is not { } p)
                    return false;
                Place(category, p.Item, p.Worth, slots, exclusive, ref left, ref total);
            }
        }

        // 2. Better choices where the budget allows: swap a required child for a better one, best gain per point first.
        bool improved = true;
        while (improved)
        {
            improved = false;
            (LoadoutCategorySpec Category, CatalogItemSpec Out, CatalogItemSpec In, float Gain, int Extra)? bestSwap = null;
            foreach (LoadoutCategorySpec category in order)
                foreach (CatalogItemSpec placed in slots[category.Id])
                {
                    float placedWorth = fits[category.Id].FirstOrDefault(f => f.Item == placed).Worth;
                    foreach ((CatalogItemSpec item, float worth) in fits[category.Id])
                    {
                        if (slots[category.Id].Contains(item) || worth <= placedWorth + 1e-4f)
                            continue;
                        int extra = item.BudgetCost - placed.BudgetCost;
                        if (extra > left || (!string.IsNullOrEmpty(item.ExclusiveGroup) && item.ExclusiveGroup != placed.ExclusiveGroup && exclusive.Contains(item.ExclusiveGroup)))
                            continue;
                        float gain = worth - placedWorth;
                        float rate = gain / Math.Max(1, extra);
                        if (bestSwap is null || rate > bestSwap.Value.Gain / Math.Max(1, bestSwap.Value.Extra))
                            bestSwap = (category, placed, item, gain, extra);
                    }
                }
            if (bestSwap is { } s)
            {
                slots[s.Category.Id].Remove(s.Out);
                if (!string.IsNullOrEmpty(s.Out.ExclusiveGroup))
                    exclusive.Remove(s.Out.ExclusiveGroup);
                left += s.Out.BudgetCost;
                total -= fits[s.Category.Id].First(f => f.Item == s.Out).Worth;
                Place(s.Category, s.In, s.Gain + fits[s.Category.Id].First(f => f.Item == s.Out).Worth, slots, exclusive, ref left, ref total);
                improved = true;
            }
        }

        // 3. Optional children worth their cost, best value per point first.
        while (true)
        {
            (LoadoutCategorySpec Category, CatalogItemSpec Item, float Worth)? next = null;
            float bestRate = 0;
            foreach (LoadoutCategorySpec category in order)
            {
                if (slots[category.Id].Count >= category.Max || (slots.GetValueOrDefault(category.ParentCategory!)?.Count ?? 0) == 0)
                    continue;
                bool cosmetic = LoadoutRoles.IsCosmetic(category.Role);
                foreach ((CatalogItemSpec item, float worth) in fits[category.Id])
                {
                    if (slots[category.Id].Contains(item) || item.BudgetCost > left || !Free(item, exclusive))
                        continue;
                    // [guess] a cosmetic is worn when the player likes it; an attachment when it is worth a little more than nothing
                    if (worth < (cosmetic ? 0.02f : 0.12f))
                        continue;
                    float rate = worth / (1 + item.BudgetCost);
                    if (rate > bestRate)
                    {
                        bestRate = rate;
                        next = (category, item, worth);
                    }
                }
            }
            if (next is not { } n)
                break;
            Place(n.Category, n.Item, n.Worth, slots, exclusive, ref left, ref total);
        }
        if (budget is { } b)
            spent = b - left;
        return true;
    }

    private static string Key(Option[] picks) => string.Join("|", picks.Select(o => string.Join(",", o.Items.Select(i => i.Id))));

    private static bool Free(CatalogItemSpec item, HashSet<string> exclusive) =>
        string.IsNullOrEmpty(item.ExclusiveGroup) || !exclusive.Contains(item.ExclusiveGroup);

    private static void Place(LoadoutCategorySpec category, CatalogItemSpec item, float worth, Dictionary<string, List<CatalogItemSpec>> slots,
        HashSet<string> exclusive, ref int left, ref float total)
    {
        slots[category.Id].Add(item);
        if (!string.IsNullOrEmpty(item.ExclusiveGroup))
            exclusive.Add(item.ExclusiveGroup);
        if (left != int.MaxValue)
            left -= item.BudgetCost;
        total += worth;
    }

    public static bool SameItems(CustomLoadoutSpec a, CustomLoadoutSpec b)
    {
        IEnumerable<string> Flat(CustomLoadoutSpec l) => l.Slots.Where(kv => kv.Value.Count > 0)
            .SelectMany(kv => kv.Value.Select(v => kv.Key + "=" + v)).Order(StringComparer.Ordinal);
        return Flat(a).SequenceEqual(Flat(b), StringComparer.Ordinal);
    }

    /// <summary>Whether two loadouts carry the same gear, whatever they look like (outfits, headgear and camos left out).</summary>
    public static bool SameGear(LoadoutCatalog catalog, CustomLoadoutSpec a, CustomLoadoutSpec b)
    {
        IEnumerable<string> Flat(CustomLoadoutSpec l) => l.Slots
            .Where(kv => kv.Value.Count > 0 && catalog.Categories.TryGetValue(kv.Key, out LoadoutCategorySpec? c) && !LoadoutRoles.IsCosmetic(c.Role))
            .SelectMany(kv => kv.Value.Select(v => kv.Key + "=" + v)).Order(StringComparer.Ordinal);
        return Flat(a).SequenceEqual(Flat(b), StringComparer.Ordinal);
    }

    internal static Dictionary<string, List<string>> Copy(Dictionary<string, List<string>> slots) =>
        slots.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value), StringComparer.Ordinal);
}
