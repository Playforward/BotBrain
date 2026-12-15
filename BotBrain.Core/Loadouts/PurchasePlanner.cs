using BotBrain.Protocol;

namespace BotBrain.Core.Loadouts;

/// <summary>
/// What a player buys between matches: currency on items (looking a few
/// levels ahead and saving for a dream item rather than spending down on
/// filler), skill points on skills (lifting a wanted item's prerequisites),
/// purchase groups valued with their siblings, and in-place upgrades. It
/// spends a copy of the holdings so the loadout builder sees what will be
/// owned; the body processes the list in order and skips what it refuses.
/// </summary>
public static class PurchasePlanner
{
    public sealed record Result(List<string> Buys, List<ItemUpgradeRequest> Upgrades, string? SavingFor);

    /// <param name="themes">The situational builds this player leans to; their wants count at 70% [guess].</param>
    public static Result Plan(LoadoutCatalog catalog, LoadoutHoldings holdings, LoadoutScorer scorer, LoadoutTuning tuning, IReadOnlyList<string>? themes = null)
    {
        Dictionary<string, float> value = Values(catalog, holdings, scorer, themes);
        List<string> buys = [];

        // Skill points first: they are their own pool and may open items (prerequisites).
        while (true)
        {
            CatalogItemSpec? next = catalog.Items.Values
                .Where(i => i.SkillPointCost > 0 && i.Price == 0 && holdings.Buyable(i) && value.GetValueOrDefault(i.Id) >= tuning.MinPurchaseValue * 0.5f)
                .OrderByDescending(i => value.GetValueOrDefault(i.Id) / MathF.Sqrt(Math.Max(1, i.SkillPointCost)))
                .ThenBy(i => i.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (next is null)
                break;
            holdings.Buy(next);
            buys.Add(next.Id);
        }

        // Currency: what is worth having now, unless saving for something close and better.
        CatalogItemSpec? dream = Dream(catalog, holdings, value, tuning);
        while (true)
        {
            float dreamValue = dream is null ? 0 : value.GetValueOrDefault(dream.Id);
            CatalogItemSpec? next = catalog.Items.Values
                .Where(i => i.Price > 0 && holdings.Buyable(i) && value.GetValueOrDefault(i.Id) >= tuning.MinPurchaseValue)
                .Where(i => dream is null
                    || holdings.Currency - i.Price >= dream.Price
                    || value.GetValueOrDefault(i.Id) >= dreamValue * tuning.SavingsValueRatio)
                .OrderByDescending(i => value.GetValueOrDefault(i.Id))
                .ThenBy(i => i.Price)
                .ThenBy(i => i.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (next is null)
                break;
            holdings.Buy(next);
            buys.Add(next.Id);
            if (dream is not null && holdings.Usable(dream))
                dream = null;
        }

        // Upgrades of owned items, best first, while money lasts (keeping the dream's price back).
        List<ItemUpgradeRequest> upgrades = [];
        foreach (CatalogItemSpec item in catalog.Items.Values.Where(i => i.UpgradeTiers is { Count: > 0 } && holdings.Usable(i))
                     .OrderByDescending(i => value.GetValueOrDefault(i.Id)).ThenBy(i => i.Id, StringComparer.Ordinal))
        {
            int start = holdings.TierOf(item.Id), current = start;
            foreach (UpgradeTierSpec tier in item.UpgradeTiers!.Where(t => t.Tier > current).OrderBy(t => t.Tier))
            {
                int reserve = dream?.Price ?? 0;
                if (tier.Price > holdings.Currency - reserve || !holdings.UsageOk(tier.Usage))
                    break;
                holdings.Upgrade(item.Id, tier.Tier, tier.Price);
                current = tier.Tier;
            }
            if (current > start)
                upgrades.Add(new ItemUpgradeRequest { ItemId = item.Id, TargetTier = current });
        }
        return new Result(buys, upgrades, dream?.Id);
    }

    /// <summary>
    /// The appeal of each item to this player: its best fit across the
    /// signature build and the situational ones; skills and prerequisites lifted
    /// by what they open; a group's head by its siblings; cosmetics by looks.
    /// </summary>
    internal static Dictionary<string, float> Values(LoadoutCatalog catalog, LoadoutHoldings holdings, LoadoutScorer scorer, IReadOnlyList<string>? themes)
    {
        Dictionary<string, float> value = new(StringComparer.Ordinal);
        foreach (CatalogItemSpec item in catalog.Items.Values)
        {
            if (!holdings.TeamOk(item))
                continue;
            LoadoutCategorySpec? category = catalog.FirstCategory(item);
            if (category is null)
                continue;
            float v;
            if (LoadoutRoles.IsCosmetic(category.Role))
                v = 0.15f * scorer.Look(item);
            else
            {
                float s = scorer.Score(item);
                foreach (string theme in themes ?? [])
                    if (LoadoutScorer.Themes.TryGetValue(theme, out IReadOnlyDictionary<string, float>? wants))
                        s = MathF.Max(s, 0.7f * scorer.Score(item, wants));
                v = s * LoadoutScorer.RoleWeight(category) / 0.6f;
            }
            value[item.Id] = v;
        }
        // Prerequisites carry what they open (two passes reach a chain of three).
        for (int pass = 0; pass < 2; pass++)
            foreach (CatalogItemSpec item in catalog.Items.Values)
                if (item.PrereqIds is { Count: > 0 } prereqs && value.TryGetValue(item.Id, out float v) && !holdings.Usable(item))
                    foreach (string id in prereqs)
                        if (value.TryGetValue(id, out float own))
                            value[id] = MathF.Max(own, 0.9f * v);
        // A purchase group is worth its best member plus half the rest.
        foreach (CatalogItemSpec item in catalog.Items.Values)
        {
            IReadOnlyList<CatalogItemSpec> group = catalog.GroupOf(item);
            if (group.Count < 2 || !value.ContainsKey(item.Id))
                continue;
            float siblings = group.Where(g => g.Id != item.Id && !holdings.Usable(g)).Sum(g => value.GetValueOrDefault(g.Id));
            value[item.Id] += 0.5f * siblings;
        }
        return value;
    }

    /// <summary>
    /// The item worth saving for: the best-valued priced item that unlocks
    /// within the look-ahead (or is unlocked and just too dear now), when it
    /// beats everything affordable today and the money can get there.
    /// </summary>
    private static CatalogItemSpec? Dream(LoadoutCatalog catalog, LoadoutHoldings holdings, Dictionary<string, float> value, LoadoutTuning tuning)
    {
        float bestNow = catalog.Items.Values.Where(i => i.Price > 0 && holdings.Buyable(i)).Select(i => value.GetValueOrDefault(i.Id)).DefaultIfEmpty(0).Max();
        CatalogItemSpec? dream = catalog.Items.Values
            .Where(i => i.Price > 0 && i.SkillPointCost == 0 && !holdings.Usable(i) && holdings.TeamOk(i) && holdings.AwardsOk(i)
                && i.UnlockLevel <= holdings.Level + tuning.SavingsLookaheadLevels
                && (i.UnlockLevel > holdings.Level || i.Price > holdings.Currency)
                && holdings.PrereqsOk(i))
            .OrderByDescending(i => value.GetValueOrDefault(i.Id))
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (dream is null || value.GetValueOrDefault(dream.Id) <= bestNow * 1.1f)
            return null;
        // Too far off (more than three times the money in hand) is a wish, not a plan [guess].
        return dream.Price <= Math.Max(holdings.Currency, 1) * 3 ? dream : null;
    }
}
