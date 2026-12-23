using BotBrain.Protocol;

namespace BotBrain.Core.Loadouts;

/// <summary>
/// How much one player wants one item (the tag affinity): from the persona's
/// archetype, gear habits and cast, a personal taste per item, the item's
/// power tier and how much the player has used it. Only tags and numbers are
/// read, never an id's meaning. Every weight is a [guess]; the main
/// ones are in <see cref="LoadoutTuning"/>.
/// </summary>
public sealed class LoadoutScorer
{
    private readonly Persona _p;
    private readonly LoadoutTuning _tuning;
    private readonly LoadoutHoldings? _holdings;
    private readonly Dictionary<string, float> _tagWeights = new(StringComparer.Ordinal);

    public AestheticStyle Style { get; }
    public Persona Persona => _p;

    /// <summary>What every player sees in a kind of thing, whoever they are [guess].</summary>
    private static readonly Dictionary<string, float> Generic = new(StringComparer.Ordinal)
    {
        ["assault"] = 0.45f, ["smg"] = 0.30f, ["lmg"] = 0.30f, ["sniper"] = 0.25f, ["shotgun"] = 0.20f, ["sidearm"] = 0.20f, ["launcher"] = 0.30f,
        ["heal_self"] = 0.60f, /* 0.35 until 2026-12-22: half a live match's lives had no way to heal [guess] */ ["medkit"] = 0.25f, ["revive"] = 0.20f, ["repair"] = 0.20f, ["frag"] = 0.35f, ["smoke"] = 0.20f,
        ["flash"] = 0.20f, ["gas"] = 0.15f, ["mine_ap"] = 0.15f, ["mine_at"] = 0.15f, ["sensor"] = 0.15f, ["jammer"] = 0.10f,
        ["optic_short"] = 0.55f, ["optic_mid"] = 0.45f, ["optic_long"] = 0.10f, ["suppressor"] = 0.15f, ["foregrip"] = 0.25f,
        ["bipod"] = 0.05f, ["ext_mag"] = 0.20f, ["underbarrel_gl"] = 0.15f,
        ["armor_light"] = 0.30f, ["armor_med"] = 0.40f, ["armor_heavy"] = 0.35f,
        ["perk_stealth"] = 0.20f, ["perk_speed"] = 0.25f, ["perk_revive"] = 0.15f, ["perk_reload"] = 0.30f, ["perk_ammo"] = 0.20f,
        ["perk_explosive"] = 0.15f, ["perk_repair"] = 0.10f, ["perk_stability"] = 0.30f,
    };

    /// <summary>The archetypes' favourite kinds [guess].</summary>
    private static readonly Dictionary<PlayArchetype, string[]> Favourites = new()
    {
        [PlayArchetype.Rusher] = ["smg", "shotgun", "armor_light", "optic_short", "flash", "frag", "perk_speed"],
        [PlayArchetype.Camper] = ["sniper", "optic_long", "bipod", "mine_ap", "sensor", "armor_light", "suppressor"],
        [PlayArchetype.Flanker] = ["suppressor", "assault", "smg", "armor_light", "perk_stealth", "smoke"],
        [PlayArchetype.Duelist] = ["assault", "optic_short", "optic_mid", "foregrip", "heal_self", "perk_stability"],
        [PlayArchetype.Menace] = ["lmg", "launcher", "armor_heavy", "bipod", "ext_mag", "frag", "gas", "perk_ammo"],
        [PlayArchetype.Medic] = ["medkit", "revive", "perk_revive", "smoke", "armor_light", "armor_med"],
        [PlayArchetype.Gearhead] = ["repair", "perk_repair", "mine_at", "launcher", "armor_med", "sensor"],
        [PlayArchetype.Breacher] = ["shotgun", "smg", "flash", "frag", "underbarrel_gl", "armor_heavy"],
        [PlayArchetype.Casual] = [],
        [PlayArchetype.Wildcard] = [],
    };

    /// <summary>The situational builds of a player's other slots, and the kinds each wants more of [guess].</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, float>> Themes = new Dictionary<string, IReadOnlyDictionary<string, float>>(StringComparer.Ordinal)
    {
        ["support"] = new Dictionary<string, float> { ["medkit"] = 1.2f, ["revive"] = 1.0f, ["perk_revive"] = 0.8f, ["heal_self"] = 0.4f, ["smoke"] = 0.5f, ["armor_med"] = 0.2f },
        ["anti_vehicle"] = new Dictionary<string, float> { ["launcher"] = 1.2f, ["mine_at"] = 1.0f, ["repair"] = 1.0f, ["perk_repair"] = 0.6f, ["perk_explosive"] = 0.5f },
        ["long_range"] = new Dictionary<string, float> { ["sniper"] = 1.2f, ["optic_long"] = 1.0f, ["optic_mid"] = 0.5f, ["bipod"] = 0.6f, ["mine_ap"] = 0.4f, ["sensor"] = 0.4f, ["suppressor"] = 0.3f },
        ["cqb"] = new Dictionary<string, float> { ["smg"] = 1.0f, ["shotgun"] = 1.0f, ["flash"] = 0.6f, ["frag"] = 0.5f, ["optic_short"] = 0.6f, ["armor_heavy"] = 0.3f, ["perk_speed"] = 0.4f },
        ["assault"] = new Dictionary<string, float> { ["assault"] = 1.0f, ["optic_mid"] = 0.5f, ["foregrip"] = 0.5f, ["frag"] = 0.4f, ["armor_med"] = 0.4f, ["ext_mag"] = 0.3f },
    };

    /// <summary>The kinds a theme needs in hand to be worth a slot.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> ThemeKeys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["support"] = ["medkit", "revive"],
        ["anti_vehicle"] = ["launcher", "mine_at", "repair"],
        ["long_range"] = ["sniper"],
        ["cqb"] = ["smg", "shotgun"],
        ["assault"] = ["assault"],
    };

    public LoadoutScorer(Persona persona, LoadoutTuning tuning, LoadoutHoldings? holdings = null)
    {
        _p = persona;
        _tuning = tuning;
        _holdings = holdings;
        Style = persona.Aesthetic;
        GearHabits habits = GearHabits.Of(persona);
        foreach ((string tag, float w) in Generic)
            _tagWeights[tag] = w;
        foreach (string tag in Favourites[persona.Archetype])
            Add(tag, 1.0f);
        Add("medkit", 0.8f * habits.Medic);
        Add("revive", 0.8f * habits.Medic);
        Add("perk_revive", 0.8f * habits.Medic);
        Add("repair", 0.8f * habits.Engineer);
        Add("perk_repair", 0.8f * habits.Engineer);
        Add("mine_at", 0.5f * habits.Engineer);
        Add("frag", 0.6f * habits.Thrower);
        Add("flash", 0.5f * habits.Thrower);
        Add("gas", 0.4f * habits.Thrower);
        Add("smoke", 0.6f * habits.Smoker);
        switch (persona.Cast)
        {
            case CastKind.Holder:
                Add("mine_ap", 0.4f); Add("sensor", 0.4f); Add("optic_long", 0.3f); Add("bipod", 0.3f);
                break;
            case CastKind.Rusher:
                Add("smg", 0.4f); Add("armor_light", 0.3f); Add("perk_speed", 0.4f); Add("shotgun", 0.3f);
                break;
            case CastKind.StatPadder:
                Add("optic_mid", 0.3f); Add("optic_long", 0.3f); Add("armor_heavy", 0.3f); Add("heal_self", 0.3f);
                break;
        }
    }

    private void Add(string tag, float w) => _tagWeights[tag] = _tagWeights.GetValueOrDefault(tag) + w;

    public float TagWeight(string tag) => _tagWeights.GetValueOrDefault(tag);

    /// <summary>
    /// How much the player wants a combat item (gun, gear, armour, attachment,
    /// perk, skill), with an optional theme's extra wants: the strongest tag
    /// plus a third of the rest, a personal taste, the power tier and
    /// familiarity. Always above zero.
    /// </summary>
    public float Score(CatalogItemSpec item, IReadOnlyDictionary<string, float>? theme = null)
    {
        float best = 0, sum = 0;
        foreach (string tag in item.Tags)
        {
            float w = TagWeight(tag) + (theme?.GetValueOrDefault(tag) ?? 0);
            sum += w;
            best = MathF.Max(best, w);
        }
        float affinity = best + 0.35f * (sum - best);
        float amp = _p.Archetype is PlayArchetype.Casual or PlayArchetype.Wildcard ? _tuning.WideJitter : _tuning.Jitter;
        float taste = PersonaHash.Float(_p.Seed, "loadout_taste:" + item.Id, -amp, amp);
        float tier = _tuning.PowerTierBonus * Math.Clamp(item.PowerTier, 0f, 1f);
        if (_holdings is not null && item.UpgradeTiers is { Count: > 0 } tiers && _holdings.TierOf(item.Id) is > 0 and var t)
            tier += tiers.Where(x => x.Tier <= t).Sum(x => x.PowerBonus) * _tuning.PowerTierBonus;
        float familiar = 0;
        if (_holdings?.KillsWith(item.Id) is > 0 and var kills)
            familiar = MathF.Min(_tuning.FamiliarityMax, 0.12f * MathF.Log10(1 + kills));
        return MathF.Max(0.02f, 0.15f + affinity + taste + tier + familiar);
    }

    /// <summary>
    /// How much the player likes how an item looks, by <see cref="Style"/>:
    /// tags that suit it, the power tier for show-offs, the starter look for
    /// purists, a personal taste, and a pull toward what was just earned.
    /// </summary>
    public float Look(CatalogItemSpec item, IReadOnlyCollection<string>? recent = null)
    {
        bool Has(string tag) => item.Tags.Contains(tag);
        float s = 0.2f;
        switch (Style)
        {
            case AestheticStyle.Tactical:
                if (Has("tactical")) s += 1.0f;
                if (Has("camo_dark")) s += 0.6f;
                if (Has("flashy") || Has("goofy")) s -= 0.4f;
                break;
            case AestheticStyle.ShowOff:
                if (Has("flashy")) s += 0.8f;
                if (Has("prestige")) s += 1.0f;
                if (Has("rare")) s += 0.8f;
                if (Has("camo_bright")) s += 0.5f;
                s += 1.0f * Math.Clamp(item.PowerTier, 0f, 1f);
                if (Has("default_starter")) s -= 0.5f;
                break;
            case AestheticStyle.Edgy2010:
                if (Has("edgy")) s += 1.0f;
                if (Has("camo_dark")) s += 0.7f;
                if (Has("goofy")) s -= 0.3f;
                break;
            case AestheticStyle.Goofy:
                if (Has("goofy")) s += 1.0f;
                if (Has("flashy")) s += 0.5f;
                if (Has("camo_bright")) s += 0.3f;
                if (Has("tactical")) s -= 0.2f;
                break;
            case AestheticStyle.DefaultPurist:
                s += Has("default_starter") ? 1.5f : -0.3f;
                break;
        }
        if (Style != AestheticStyle.DefaultPurist && recent is not null && recent.Contains(item.Id))
            s += Style == AestheticStyle.ShowOff ? 0.9f : 0.5f;
        s += PersonaHash.Float(_p.Seed, "loadout_look:" + item.Id, -0.3f, 0.3f);
        return s;
    }

    /// <summary>How much a category's item counts toward a whole loadout [guess].</summary>
    public static float RoleWeight(LoadoutCategorySpec category) => category.Role switch
    {
        LoadoutRoles.Primary => 1.0f,
        LoadoutRoles.Secondary => 0.25f,
        LoadoutRoles.Heavy => 0.55f,
        LoadoutRoles.Equipment => 0.60f,
        LoadoutRoles.Armor => 0.50f,
        LoadoutRoles.Perk => 0.50f,
        // On the gun in hand most of the time: an optic is worth more than a whole backup gun.
        LoadoutRoles.Attachment => 0.50f,
        LoadoutRoles.Skill => 0.55f,
        _ => 0.10f,
    };
}
