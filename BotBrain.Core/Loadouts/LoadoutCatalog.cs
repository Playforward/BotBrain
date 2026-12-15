using BotBrain.Protocol;

namespace BotBrain.Core.Loadouts;

/// <summary>A <see cref="LoadoutRulesSpec"/> indexed for quick look-ups.</summary>
public sealed class LoadoutCatalog
{
    public LoadoutRulesSpec Rules { get; }
    public IReadOnlyDictionary<string, CatalogItemSpec> Items { get; }
    public IReadOnlyDictionary<string, LoadoutCategorySpec> Categories { get; }
    private readonly Dictionary<string, List<CatalogItemSpec>> _byCategory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CatalogItemSpec>> _byGroup = new(StringComparer.Ordinal);

    public LoadoutCatalog(LoadoutRulesSpec rules)
    {
        Rules = rules;
        Dictionary<string, CatalogItemSpec> items = new(StringComparer.Ordinal);
        foreach (CatalogItemSpec item in rules.Catalog)
            items.TryAdd(item.Id, item);
        Items = items;
        Dictionary<string, LoadoutCategorySpec> categories = new(StringComparer.Ordinal);
        foreach (LoadoutCategorySpec category in rules.Categories)
            categories.TryAdd(category.Id, category);
        Categories = categories;
        foreach (CatalogItemSpec item in items.Values)
        {
            foreach (string category in item.Categories)
            {
                if (!_byCategory.TryGetValue(category, out List<CatalogItemSpec>? list))
                    _byCategory[category] = list = [];
                list.Add(item);
            }
            if (!string.IsNullOrEmpty(item.PurchaseGroup))
            {
                if (!_byGroup.TryGetValue(item.PurchaseGroup, out List<CatalogItemSpec>? group))
                    _byGroup[item.PurchaseGroup] = group = [];
                group.Add(item);
            }
        }
    }

    public CatalogItemSpec? Find(string id) => Items.GetValueOrDefault(id);

    public IReadOnlyList<CatalogItemSpec> InCategory(string category) =>
        _byCategory.TryGetValue(category, out List<CatalogItemSpec>? list) ? list : [];

    /// <summary>Every item sharing <paramref name="item"/>'s purchase group (itself included); just itself when it has none.</summary>
    public IReadOnlyList<CatalogItemSpec> GroupOf(CatalogItemSpec item) =>
        !string.IsNullOrEmpty(item.PurchaseGroup) && _byGroup.TryGetValue(item.PurchaseGroup, out List<CatalogItemSpec>? group) ? group : [item];

    /// <summary>The role of the first category the item may go in ("" for none).</summary>
    public string RoleOf(CatalogItemSpec item)
    {
        foreach (string category in item.Categories)
            if (Categories.TryGetValue(category, out LoadoutCategorySpec? spec))
                return spec.Role;
        return "";
    }

    public LoadoutCategorySpec? FirstCategory(CatalogItemSpec item)
    {
        foreach (string category in item.Categories)
            if (Categories.TryGetValue(category, out LoadoutCategorySpec? spec))
                return spec;
        return null;
    }

    /// <summary>Categories a loadout is built from: not profile slots, not owned-only skills.</summary>
    public IEnumerable<LoadoutCategorySpec> LoadoutCategories =>
        Rules.Categories.Where(c => !c.IsProfileSlot && c.Role != LoadoutRoles.Skill);

    public IEnumerable<LoadoutCategorySpec> ProfileCategories => Rules.Categories.Where(c => c.IsProfileSlot);
}

/// <summary>
/// What one soldier has, as the body told it (<see cref="LoadoutStateMessage"/>),
/// and the rules of having more: what is usable now, what can be bought. The
/// planners work on a copy and spend it as they shop; the body judges the real thing.
/// </summary>
public sealed class LoadoutHoldings
{
    private readonly LoadoutCatalog _catalog;
    private readonly HashSet<string> _owned;
    private readonly HashSet<string> _awards;
    private readonly Dictionary<string, ItemUsageRecord> _usage;
    private readonly Dictionary<string, int> _tiers;

    public int Team { get; }
    public int Level { get; }
    public int Currency { get; private set; }
    public int SkillPoints { get; private set; }
    public IReadOnlySet<string> Owned => _owned;
    public IReadOnlyDictionary<string, int> Tiers => _tiers;

    public LoadoutHoldings(LoadoutCatalog catalog, LoadoutStateMessage state, int team)
    {
        _catalog = catalog;
        Team = team;
        Level = state.Level;
        Currency = state.Currency;
        SkillPoints = state.SkillPoints;
        _owned = new HashSet<string>(state.OwnedIds, StringComparer.Ordinal);
        _awards = new HashSet<string>(state.UnlockedAwards ?? [], StringComparer.Ordinal);
        _usage = new Dictionary<string, ItemUsageRecord>(state.ItemUsage ?? [], StringComparer.Ordinal);
        _tiers = new Dictionary<string, int>(state.ItemTiers ?? [], StringComparer.Ordinal);
    }

    private LoadoutHoldings(LoadoutHoldings other)
    {
        _catalog = other._catalog;
        Team = other.Team;
        Level = other.Level;
        Currency = other.Currency;
        SkillPoints = other.SkillPoints;
        _owned = new HashSet<string>(other._owned, StringComparer.Ordinal);
        _awards = other._awards;
        _usage = other._usage;
        _tiers = new Dictionary<string, int>(other._tiers, StringComparer.Ordinal);
    }

    public LoadoutHoldings Clone() => new(this);

    public bool TeamOk(CatalogItemSpec item) => item.Teams is not { Count: > 0 } teams || teams.Contains(Team);
    public bool LevelOk(CatalogItemSpec item) => item.UnlockLevel <= Level;
    public bool AwardsOk(CatalogItemSpec item) => item.RequiredAwards is not { Count: > 0 } awards || awards.All(_awards.Contains);
    public bool UsageOk(UsageGateSpec? gate) => gate is null || UsageOf(gate.TargetId, gate.Metric) >= gate.Threshold;

    public float UsageOf(string id, string metric)
    {
        if (!_usage.TryGetValue(id, out ItemUsageRecord? record))
            return 0;
        return metric switch
        {
            "kills" => record.Kills,
            "uses" => record.Uses,
            "xp" => record.Xp,
            "time_s" => record.TimeS,
            _ => 0,
        };
    }

    public long KillsWith(string id) => _usage.TryGetValue(id, out ItemUsageRecord? record) ? record.Kills : 0;

    /// <summary>Every prerequisite owned (or itself free to have).</summary>
    public bool PrereqsOk(CatalogItemSpec item) => PrereqsOk(item, 0);

    private bool PrereqsOk(CatalogItemSpec item, int depth)
    {
        if (item.PrereqIds is not { Count: > 0 } prereqs)
            return true;
        if (depth > 8)
            return false;
        foreach (string id in prereqs)
        {
            if (_owned.Contains(id))
                continue;
            if (_catalog.Find(id) is not { } prereq || !IsFree(prereq, depth + 1))
                return false;
        }
        return true;
    }

    /// <summary>Free once its gates are met: no price in currency or points.</summary>
    private bool IsFree(CatalogItemSpec item, int depth) =>
        item.Price == 0 && item.SkillPointCost == 0 && TeamOk(item) && LevelOk(item) && AwardsOk(item) && UsageOk(item.UnlockUsage) && PrereqsOk(item, depth);

    /// <summary>The soldier may use it now: owned, or free with every gate met.</summary>
    public bool Usable(CatalogItemSpec item) => TeamOk(item) && (_owned.Contains(item.Id) || IsFree(item, 0));

    /// <summary>Every gate but the price is met and it is not had yet.</summary>
    public bool Eligible(CatalogItemSpec item) =>
        !Usable(item) && (item.Price > 0 || item.SkillPointCost > 0) && TeamOk(item) && LevelOk(item) && AwardsOk(item)
        && UsageOk(item.UnlockUsage) && PrereqsOk(item);

    public bool Affordable(CatalogItemSpec item) => item.Price <= Currency && item.SkillPointCost <= SkillPoints;

    public bool Buyable(CatalogItemSpec item) => Eligible(item) && Affordable(item);

    /// <summary>Spends the price and owns the item and its purchase group.</summary>
    public void Buy(CatalogItemSpec item)
    {
        Currency -= item.Price;
        SkillPoints -= item.SkillPointCost;
        foreach (CatalogItemSpec member in _catalog.GroupOf(item))
            _owned.Add(member.Id);
        _owned.Add(item.Id);
    }

    public int TierOf(string id) => _tiers.GetValueOrDefault(id);

    public void Upgrade(string id, int tier, int price)
    {
        Currency -= price;
        _tiers[id] = tier;
    }
}
