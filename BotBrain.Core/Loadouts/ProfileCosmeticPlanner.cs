using BotBrain.Protocol;

namespace BotBrain.Core.Loadouts;

/// <summary>
/// A player's account-wide look: face, voice, emblem, calling card, title,
/// icon, showcased medals. Identity is permanent — a face and a voice once
/// picked are never changed, so people know a regular on sight — and other
/// picks stay unless something new was just earned that the player wants to
/// show off ("earned flexing", by <see cref="AestheticStyle"/>). A purist
/// keeps the starter look on purpose.
/// </summary>
public static class ProfileCosmeticPlanner
{
    public static Dictionary<string, List<string>> Plan(LoadoutCatalog catalog, LoadoutHoldings holdings, LoadoutScorer scorer,
        LoadoutStateMessage state, LoadoutTuning tuning)
    {
        Dictionary<string, List<string>> result = new(StringComparer.Ordinal);
        HashSet<string> recent = new(state.RecentUnlocks ?? [], StringComparer.Ordinal);
        ulong seed = scorer.Persona.Seed;
        foreach (LoadoutCategorySpec category in catalog.ProfileCategories)
        {
            List<CatalogItemSpec> usable = [.. catalog.InCategory(category.Id).Where(holdings.Usable).OrderBy(i => i.Id, StringComparer.Ordinal)];
            List<string> now = [.. (state.CurrentProfileSlots?.GetValueOrDefault(category.Id) ?? [])
                .Where(id => catalog.Find(id) is { } item && holdings.Usable(item))];
            int max = Math.Max(1, category.Max);
            if (usable.Count == 0)
                continue;

            // Identity: who the player is never changes once chosen.
            if (category.Role is LoadoutRoles.Head or LoadoutRoles.Voice)
            {
                if (now.Count > 0)
                    result[category.Id] = now;
                else
                    result[category.Id] = [usable[PersonaHash.Int(seed, "profile_identity:" + category.Role, 0, usable.Count - 1)].Id];
                continue;
            }

            if (now.Count > 0)
            {
                List<string> keep = [.. now];
                List<CatalogItemSpec> fresh = [.. usable.Where(i => recent.Contains(i.Id) && !keep.Contains(i.Id))
                    .OrderByDescending(i => scorer.Look(i, recent)).ThenBy(i => i.Id, StringComparer.Ordinal)];
                foreach (CatalogItemSpec item in fresh)
                {
                    float chance = scorer.Style switch
                    {
                        AestheticStyle.DefaultPurist => 0f,
                        AestheticStyle.ShowOff => 1f,
                        _ => tuning.FlexChance,
                    };
                    if (PersonaHash.Unit(seed, "profile_flex:" + category.Id + ":" + item.Id) >= chance)
                        continue;
                    if (scorer.Style != AestheticStyle.ShowOff && scorer.Look(item, recent) < 0.3f)
                        continue; // not their look, new or not
                    if (keep.Count >= max)
                    {
                        // Out goes the one they like least.
                        string least = keep.OrderBy(id => catalog.Find(id) is { } i ? scorer.Look(i) : 0).First();
                        keep.Remove(least);
                    }
                    keep.Add(item.Id);
                }
                result[category.Id] = keep;
                continue;
            }

            // Nothing chosen yet: the player's taste, the purist's starter.
            int count = Math.Max(category.Min, max);
            result[category.Id] = [.. usable.OrderByDescending(i => scorer.Look(i, recent)).ThenBy(i => i.Id, StringComparer.Ordinal)
                .Take(count).Select(i => i.Id)];
        }
        return result;
    }
}
