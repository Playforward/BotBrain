namespace BotBrain.Protocol;

// Custom loadouts, unlocks, progression and profile identity (agreed
// 2026-12-11, docs/ATTACH-PROTOCOL.md section 5.4). All optional: a body that
// declares no Manifest.Progression never sees any of this, and an older
// brain ignores the two message types it does not know.
//
// Who owns what: the body (the game server) owns every player's
// record — level, currency, skill points, what is owned, stats, awards and
// the saved loadouts — for bots exactly as for people, and it is the only
// judge of what is legal. The brain is the player's mind: it is told what
// exists (ProgressionSpec) and what this soldier has (LoadoutStateMessage),
// and answers with what it would buy, build and wear (LoadoutUpdateMessage).
// The body applies what it accepts and silently skips the rest.

/// <summary>
/// What a game's custom loadouts are made of (spec 5.4): how many custom
/// slots a player keeps, the categories a loadout and a profile are built
/// from, the point budget (if any) and the catalog of every item, skill and
/// cosmetic, with how each is unlocked.
/// </summary>
public sealed class ProgressionSpec
{
    /// <summary>When players buy and build: one of <see cref="ProgressionModes"/>.</summary>
    public string Mode { get; set; } = ProgressionModes.PreSpawn;
    /// <summary>How many custom loadouts a player owns (each a <see cref="CustomLoadoutSpec.Index"/> 0..SlotCount-1).</summary>
    public int SlotCount { get; set; } = 1;
    /// <summary>A point pool every loadout's <see cref="CatalogItemSpec.BudgetCost"/> must fit in; null for a game with no pool (slots only).</summary>
    public int? Budget { get; set; }
    /// <summary>Whether the body accepts a <see cref="LoadoutUpdateMessage"/> during a match (at a respawn) or only between matches and at a seat's join.</summary>
    public bool AllowMidMatchEdit { get; set; }
    /// <summary>A name for logs and the viewer only; the brain never reasons about it.</summary>
    public string? CurrencyName { get; set; }
    public List<LoadoutCategorySpec> Categories { get; set; } = [];
    public List<CatalogItemSpec> Catalog { get; set; } = [];
}

public static class ProgressionModes
{
    /// <summary>Between lives or matches: what is owned lasts.</summary>
    public const string PreSpawn = "pre_spawn";
    /// <summary>At a shop during the match, with what was earned in it: all of it is gone at the end.</summary>
    public const string InMatchShop = "in_match_shop";
}

/// <summary>
/// The fixed role vocabulary of <see cref="LoadoutCategorySpec.Role"/>. The
/// brain reasons from these and from <see cref="CatalogItemSpec.Tags"/>,
/// never from a category's or an item's id.
/// </summary>
public static class LoadoutRoles
{
    public const string Primary = "primary", Secondary = "secondary", Heavy = "heavy", Equipment = "equipment",
        Armor = "armor", Perk = "perk", Attachment = "attachment";
    /// <summary>Owned, never equipped: a skill or unlock the player buys once (skill points, prerequisites).</summary>
    public const string Skill = "skill";
    public const string Head = "head", Voice = "voice", Outfit = "outfit", Headgear = "headgear", Facewear = "facewear",
        Emblem = "emblem", CallingCard = "calling_card", Title = "title", Icon = "icon", WeaponCamo = "weapon_camo",
        MedalShowcase = "medal_showcase", Cosmetic = "cosmetic";

    /// <summary>Roles that change only how the player looks (or sounds).</summary>
    public static bool IsCosmetic(string role) => role is Head or Voice or Outfit or Headgear or Facewear or Emblem
        or CallingCard or Title or Icon or WeaponCamo or MedalShowcase or Cosmetic;
}

/// <summary>One category of a loadout or a profile (spec 5.4).</summary>
public sealed class LoadoutCategorySpec
{
    /// <summary>The body's key for it ("primary", "gear", "primary_sight"...): opaque to the brain.</summary>
    public string Id { get; set; } = "";
    /// <summary>One of <see cref="LoadoutRoles"/>.</summary>
    public string Role { get; set; } = "";
    /// <summary>True for account-wide identity (face, voice, emblem, calling card, title, icon): one set, not one per loadout.</summary>
    public bool IsProfileSlot { get; set; }
    /// <summary>For an attachment, or an outfit worn over armour: the category whose item it hangs on.</summary>
    public string? ParentCategory { get; set; }
    /// <summary>An attachment's place on its parent: "sight", "muzzle", "magazine", "underbarrel" or "other".</summary>
    public string? AttachSlot { get; set; }
    /// <summary>Fewest items it may hold: 0 lets a player drop it to spend the budget elsewhere.</summary>
    public int Min { get; set; }
    /// <summary>Most items it may hold.</summary>
    public int Max { get; set; } = 1;
    /// <summary>No item twice in it (two of the same grenade).</summary>
    public bool Unique { get; set; } = true;
}

/// <summary>One item, skill or cosmetic of the catalog (spec 5.4).</summary>
public sealed class CatalogItemSpec
{
    /// <summary>The body's id for it; opaque to the brain.</summary>
    public string Id { get; set; } = "";
    /// <summary>The <see cref="LoadoutCategorySpec.Id"/>s it may go in.</summary>
    public List<string> Categories { get; set; } = [];
    /// <summary>The teams that may have it; null for every team.</summary>
    public List<int>? Teams { get; set; }
    /// <summary>The <see cref="KitEntrySpec.Id"/> of the gun or gear it is in play, if the kit catalog describes it.</summary>
    public int? ManifestItemId { get; set; }
    /// <summary>Its cost against <see cref="ProgressionSpec.Budget"/>; 0 in a game with no pool.</summary>
    public int BudgetCost { get; set; }
    /// <summary>The level it can be had from; 0 for a starter.</summary>
    public int UnlockLevel { get; set; }
    /// <summary>Its price in currency; 0 when it is free once unlocked.</summary>
    public int Price { get; set; }
    /// <summary>Its price in skill points; 0 for none.</summary>
    public int SkillPointCost { get; set; }
    /// <summary>Buying one item of a group gives every item of the same group.</summary>
    public string? PurchaseGroup { get; set; }
    /// <summary>Catalog ids (skills, other items) that must be owned before it can be had.</summary>
    public List<string>? PrereqIds { get; set; }
    /// <summary>A use-to-unlock gate on server-kept usage (<see cref="LoadoutStateMessage.ItemUsage"/>).</summary>
    public UsageGateSpec? UnlockUsage { get; set; }
    /// <summary>In-place upgrade tiers, lowest first.</summary>
    public List<UpgradeTierSpec>? UpgradeTiers { get; set; }
    /// <summary>Award ids (medals, ribbons, milestones) from <see cref="LoadoutStateMessage.UnlockedAwards"/> it needs.</summary>
    public List<string>? RequiredAwards { get; set; }
    /// <summary>For a child (an attachment, an outfit over armour): the parent ids that take it; null for any in the parent category.</summary>
    public List<string>? CompatibleParents { get; set; }
    /// <summary>For a parent: child category id → the item that must fill it unless another compatible item does (a gun's iron sights).</summary>
    public Dictionary<string, string>? RequiredChildren { get; set; }
    /// <summary>No two items sharing this key in one loadout.</summary>
    public string? ExclusiveGroup { get; set; }
    /// <summary>Its standing within its role, 0 (starter) to 1 (top of the tree, rarest): what veterans and show-offs value.</summary>
    public float PowerTier { get; set; }
    /// <summary>Game-agnostic tags (<see cref="LoadoutTags"/>): what it is for and how it looks.</summary>
    public List<string> Tags { get; set; } = [];
    /// <summary>A name for logs and the viewer only; the brain never reasons about it.</summary>
    public string? Label { get; set; }
}

/// <summary>The fixed tag vocabulary of <see cref="CatalogItemSpec.Tags"/> (spec 5.4).</summary>
public static class LoadoutTags
{
    public static readonly IReadOnlySet<string> Combat = new HashSet<string>(StringComparer.Ordinal)
    {
        "assault", "smg", "sniper", "shotgun", "lmg", "sidearm", "launcher",
        "heal_self", "medkit", "revive", "repair", "frag", "smoke", "flash", "gas", "mine_ap", "mine_at", "sensor", "jammer",
        "optic_short", "optic_mid", "optic_long", "suppressor", "foregrip", "bipod", "ext_mag", "underbarrel_gl",
        "armor_light", "armor_med", "armor_heavy",
        "perk_stealth", "perk_speed", "perk_revive", "perk_reload", "perk_ammo", "perk_explosive", "perk_repair", "perk_stability",
    };

    public static readonly IReadOnlySet<string> Look = new HashSet<string>(StringComparer.Ordinal)
    {
        "tactical", "flashy", "edgy", "goofy", "prestige", "rare", "camo_dark", "camo_bright", "default_starter",
    };

    public static bool IsKnown(string tag) => Combat.Contains(tag) || Look.Contains(tag);
}

/// <summary>A use-to-unlock gate: <see cref="Metric"/> ("kills", "uses", "xp", "time_s") on <see cref="TargetId"/> at least <see cref="Threshold"/>.</summary>
public sealed class UsageGateSpec
{
    public string TargetId { get; set; } = "";
    public string Metric { get; set; } = "kills";
    public float Threshold { get; set; }
}

/// <summary>One in-place upgrade tier of an item.</summary>
public sealed class UpgradeTierSpec
{
    public int Tier { get; set; }
    public int Price { get; set; }
    public UsageGateSpec? Usage { get; set; }
    /// <summary>How much better it makes the item, in <see cref="CatalogItemSpec.PowerTier"/> units.</summary>
    public float PowerBonus { get; set; }
}

/// <summary>Server-kept use of one item, for usage gates and weapon familiarity.</summary>
public sealed class ItemUsageRecord
{
    public long Kills { get; set; }
    public long Uses { get; set; }
    public long Xp { get; set; }
    public float TimeS { get; set; }
}

/// <summary>One custom loadout: category id → the catalog ids in it.</summary>
public sealed class CustomLoadoutSpec
{
    public int Index { get; set; }
    public Dictionary<string, List<string>> Slots { get; set; } = [];
    /// <summary>Whether the body holds it legal as it stands (body to brain); the brain sends true.</summary>
    public bool Valid { get; set; } = true;
    /// <summary>A name for logs and the viewer only; the brain never reasons about it.</summary>
    public string? Label { get; set; }
}

/// <summary>
/// Body to brain (spec 5.4): one seat's soldier as the game server keeps it,
/// sent when the seat is taken (and, with <see cref="ProgressionSpec.AllowMidMatchEdit"/>,
/// whenever something new unlocks). The brain answers with <see cref="LoadoutUpdateMessage"/>.
/// </summary>
public sealed class LoadoutStateMessage
{
    public int Slot { get; set; }
    public int Level { get; set; }
    public int Currency { get; set; }
    public int SkillPoints { get; set; }
    /// <summary>This soldier's own budget, when the level sets it; null for <see cref="ProgressionSpec.Budget"/>.</summary>
    public int? BudgetOverride { get; set; }
    /// <summary>What the soldier owns: items, skills, cosmetics (free starters may be listed or left implied).</summary>
    public List<string> OwnedIds { get; set; } = [];
    public Dictionary<string, int>? ItemTiers { get; set; }
    public Dictionary<string, ItemUsageRecord>? ItemUsage { get; set; }
    /// <summary>Medals, ribbons, challenges earned so far (ids the catalog's <see cref="CatalogItemSpec.RequiredAwards"/> use).</summary>
    public List<string>? UnlockedAwards { get; set; }
    /// <summary>What is new since the soldier's last match: items, awards, cosmetics — what a player shows off.</summary>
    public List<string>? RecentUnlocks { get; set; }
    /// <summary>Career totals by the body's own stat names, for flavour; the brain assumes no names.</summary>
    public Dictionary<string, long>? CareerSummary { get; set; }
    /// <summary>
    /// Awards this soldier can still work toward, in the brain's words (2026-12-15): a player
    /// grinding a challenge picks one and plays for it. The body leaves out what play cannot aim at
    /// (deaths, wins, most valuable player) and what is already won.
    /// </summary>
    public List<ChallengeSpec>? Challenges { get; set; }
    /// <summary>
    /// The matches this soldier has played on each map, as the game keeps them,
    /// by map id (the map package's id) (2026-12-15): how well the player knows
    /// the map it is on. The game owns the count; without it the brain
    /// draws a familiarity from the persona.
    /// </summary>
    public Dictionary<string, int>? MapMatches { get; set; }
    /// <summary>The account-wide cosmetics worn now: profile category id → catalog ids.</summary>
    public Dictionary<string, List<string>>? CurrentProfileSlots { get; set; }
    public List<CustomLoadoutSpec> CurrentLoadouts { get; set; } = [];
}

/// <summary>An in-place upgrade asked for.</summary>
public sealed class ItemUpgradeRequest
{
    public string ItemId { get; set; } = "";
    public int TargetTier { get; set; }
}

/// <summary>
/// Brain to body (spec 5.4): what this player buys (in order; the body skips
/// what it refuses), upgrades, wears and builds. The body validates
/// everything, saves what it accepts to the player's record and offers the
/// saved loadouts at the next spawn's <c>loadout</c> choice.
/// </summary>
public sealed class LoadoutUpdateMessage
{
    public int Slot { get; set; }
    public List<string> BuyIds { get; set; } = [];
    public List<ItemUpgradeRequest>? Upgrades { get; set; }
    public Dictionary<string, List<string>>? ProfileSlots { get; set; }
    public List<CustomLoadoutSpec> Loadouts { get; set; } = [];
    /// <summary>The loadout the player means to spawn with by default (its signature build).</summary>
    public int PreferredSlot { get; set; }
}

/// <summary>
/// One award to work toward (body to brain, in <see cref="LoadoutStateMessage.Challenges"/>):
/// what it needs in the brain's own words (<see cref="ChallengeKinds"/>), and how far along it is.
/// </summary>
public sealed class ChallengeSpec
{
    /// <summary>The body's own name for it, for logs and the viewer; the brain never reads meaning into it.</summary>
    public string Id { get; set; } = "";
    /// <summary>What counts toward it: one of <see cref="ChallengeKinds"/>.</summary>
    public string Kind { get; set; } = "";
    /// <summary>For <see cref="ChallengeKinds.KillsWith"/>: the catalog tag of the weapon (sidearm, sniper, smg, frag, launcher, melee …).</summary>
    public string? Tag { get; set; }
    /// <summary>A career award (counted over every match) rather than one won within a single match.</summary>
    public bool Career { get; set; }
    public long Progress { get; set; }
    public long Target { get; set; }
}

/// <summary>The kinds of challenge the brain knows how to play for (2026-12-15).</summary>
public static class ChallengeKinds
{
    public const string Kills = "kills", KillsWith = "kills_with", Headshots = "headshots", LongKills = "long_kills",
        Heals = "heals", Revives = "revives", Repairs = "repairs", PlantCharges = "plant_charges", DefuseCharges = "defuse_charges",
        DestroyStructures = "destroy_structures", VehicleKills = "vehicle_kills", TurretKills = "turret_kills", Mines = "mines", Assists = "assists";
}
