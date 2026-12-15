using BotBrain.Protocol;

namespace BotBrain.Core.Loadouts;

/// <summary>
/// Checks a custom loadout against the declared <see cref="LoadoutRulesSpec"/>
/// alone: categories, counts, uniqueness, exclusive groups, the budget,
/// teams, ownership, parent compatibility and required children. The brain
/// checks every build with it before sending; a body (or the sandbox's
/// stand-in server) may use it too, but a real body keeps its own judge.
/// </summary>
public static class LoadoutValidator
{
    /// <summary>Every rule the loadout breaks, in words (empty when legal).</summary>
    public static List<string> Validate(LoadoutCatalog catalog, CustomLoadoutSpec loadout, LoadoutHoldings holdings, int? budget)
    {
        List<string> errors = [];
        Dictionary<string, List<CatalogItemSpec>> placed = new(StringComparer.Ordinal);
        HashSet<string> exclusive = new(StringComparer.Ordinal);
        int cost = 0;
        foreach ((string categoryId, List<string> ids) in loadout.Slots)
        {
            if (!catalog.Categories.TryGetValue(categoryId, out LoadoutCategorySpec? category))
            {
                errors.Add($"unknown category {categoryId}");
                continue;
            }
            if (category.IsProfileSlot || category.Role == LoadoutRoles.Skill)
            {
                if (ids.Count > 0)
                    errors.Add($"{categoryId} is not part of a loadout");
                continue;
            }
            List<CatalogItemSpec> items = [];
            foreach (string id in ids)
            {
                if (catalog.Find(id) is not { } item)
                {
                    errors.Add($"unknown item {id} in {categoryId}");
                    continue;
                }
                if (!item.Categories.Contains(categoryId))
                    errors.Add($"{Name(item)} cannot go in {categoryId}");
                if (!holdings.TeamOk(item))
                    errors.Add($"{Name(item)} is not for team {holdings.Team}");
                else if (!holdings.Usable(item))
                    errors.Add($"{Name(item)} is not owned");
                if (category.Unique && items.Any(i => i.Id == item.Id))
                    errors.Add($"{Name(item)} twice in {categoryId}");
                if (!string.IsNullOrEmpty(item.ExclusiveGroup) && !exclusive.Add(item.ExclusiveGroup))
                    errors.Add($"{Name(item)}: a second item of group {item.ExclusiveGroup}");
                cost += item.BudgetCost;
                items.Add(item);
            }
            placed[categoryId] = items;
        }

        foreach (LoadoutCategorySpec category in catalog.LoadoutCategories)
        {
            int count = placed.TryGetValue(category.Id, out List<CatalogItemSpec>? items) ? items.Count : 0;
            bool parentHas = category.ParentCategory is not { } parent || placed.GetValueOrDefault(parent) is { Count: > 0 };
            if (count > category.Max)
                errors.Add($"{category.Id}: {count} items, at most {category.Max}");
            if (parentHas && count < category.Min)
                errors.Add($"{category.Id}: {count} items, at least {category.Min}");
            if (!parentHas && count > 0)
                errors.Add($"{category.Id}: attached to an empty {category.ParentCategory}");
            if (items is null || category.ParentCategory is not { } parentId)
                continue;
            List<CatalogItemSpec> parents = placed.GetValueOrDefault(parentId) ?? [];
            foreach (CatalogItemSpec child in items)
                if (child.CompatibleParents is { } compatible && !parents.Any(p => compatible.Contains(p.Id)))
                    errors.Add($"{Name(child)} does not fit the {parentId}");
        }

        // A parent's required children: each child category must be filled (by the default or a compatible other).
        foreach ((string _, List<CatalogItemSpec> items) in placed)
            foreach (CatalogItemSpec parent in items)
                if (parent.RequiredChildren is { } required)
                    foreach ((string childCategory, string _) in required)
                        if (placed.GetValueOrDefault(childCategory) is not { Count: > 0 })
                            errors.Add($"{Name(parent)} needs something in {childCategory}");

        if (budget is { } pool && cost > pool)
            errors.Add($"costs {cost}, the budget is {pool}");
        return errors;
    }

    /// <summary>Points a loadout costs against the budget.</summary>
    public static int CostOf(LoadoutCatalog catalog, CustomLoadoutSpec loadout) =>
        loadout.Slots.Values.SelectMany(ids => ids).Sum(id => catalog.Find(id)?.BudgetCost ?? 0);

    private static string Name(CatalogItemSpec item) => item.Label is { Length: > 0 } label ? $"{label} ({item.Id})" : item.Id;
}
