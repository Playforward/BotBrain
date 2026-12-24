namespace BotBrain.Protocol;

/// <summary>
/// One thing a player can use (<see cref="Manifest.KitCatalog"/>): a gun, a piece of gear, an ability, something that works by
/// being worn, or a leader's ability. It says how it gets where it is going (<see cref="Delivery"/>), what it costs
/// (<see cref="Resource"/>) and what it does there (<see cref="Effects"/>). The brain reasons about nothing else, least of all
/// a name.
/// </summary>
public sealed class KitEntrySpec
{
    /// <summary>
    /// Its number, in one set for the whole catalog, never 0: what entities hold, loadouts list and commands name. The usual way is
    /// items from 1 and leaders' abilities from <see cref="FirstLeaderId"/>; any ids will do that are not used twice.
    /// </summary>
    public ushort Id { get; set; }
    public const ushort FirstLeaderId = 50_000;
    /// <summary>One of <see cref="SlotKinds"/>.</summary>
    public string SlotKind { get; set; } = SlotKinds.Weapon;
    /// <summary>Its class, which steers the choice of a loadout: "rifle", "sniper", "lmg", "shotgun", "pistol", "thrown", "heal_tool", "launcher"...</summary>
    public string Class { get; set; } = "";
    /// <summary>A name for logs and the viewer only; the brain never reasons about it.</summary>
    public string? Label { get; set; }
    public DeliverySpec Delivery { get; set; } = new();
    public ResourceCostSpec Resource { get; set; } = new();
    public List<EffectSpec> Effects { get; set; } = [];
    /// <summary>Who may use it and how it strikes, for a <see cref="SlotKinds.LeaderAbility"/>; null for anything else.</summary>
    public LeaderSpec? Leader { get; set; }

    /// <summary>
    /// A leader's ability in one line. <paramref name="effect"/> is <see cref="EffectKinds.Order"/>, <see cref="EffectKinds.Reveal"/>
    /// or <see cref="EffectKinds.Damage"/> (a strike); <paramref name="target"/> as <see cref="LeaderSpec.Target"/>.
    /// </summary>
    public static KitEntrySpec ForLeader(int id, string effect, string target, int rank, float cooldownS = 0, float delayS = 0, float durationS = 0,
        float radiusM = 0, float damage = 0, List<string>? targets = null, List<int>? teams = null, string? label = null) => new()
    {
        Id = checked((ushort)id), SlotKind = SlotKinds.LeaderAbility, Label = label,
        Delivery = new DeliverySpec { Kind = target == "point" ? DeliveryKinds.GroundAoe : DeliveryKinds.Ally },
        Resource = new ResourceCostSpec { Kind = CostKinds.Cooldown, CooldownS = cooldownS },
        Effects = [new EffectSpec { Kind = effect, DurationS = durationS, Targets = targets }],
        Leader = new LeaderSpec { Rank = rank, Teams = teams, Target = target, RadiusM = radiusM, DelayS = delayS, Damage = damage },
    };

    /// <summary>The effect of a kind, or null.</summary>
    public EffectSpec? Effect(string kind) => Effects.Find(e => e.Kind == kind);
}

public static class SlotKinds
{
    public const string Weapon = "weapon", Gear = "gear", Ability = "ability", LeaderAbility = "leader_ability", Passive = "passive";
}

/// <summary>How a kit entry gets from the player to where it works. Metres, seconds, degrees; 0 where a number does not apply.</summary>
public sealed class DeliverySpec
{
    /// <summary>One of <see cref="DeliveryKinds"/>.</summary>
    public string Kind { get; set; } = DeliveryKinds.Hitscan;
    /// <summary>How the trigger works: "auto" (held), "semi" (a press a round) or "single"; empty when it has none or the game does not say.</summary>
    public string Fire { get; set; } = "";
    /// <summary>The distances it is good for, [nearest, furthest].</summary>
    public float[] RangeM { get; set; } = [];
    public float ProjectileMS { get; set; }
    /// <summary>Where a blast ends, and where it does half its damage.</summary>
    public float BlastM { get; set; }
    public float BlastHalfM { get; set; }
    /// <summary>Radius of a cloud, a circle or other area it leaves or works in.</summary>
    public float AreaM { get; set; }
    /// <summary>How close the user must be to an ally, a structure or a spot; how far a passive one senses.</summary>
    public float ReachM { get; set; }
    /// <summary>The full angle of a cone, or how wide a line is seen from the user.</summary>
    public float ConeDeg { get; set; }
    /// <summary>A thrown item's fuse, launch speed and the lift the game adds above the aim.</summary>
    public float FuseS { get; set; }
    public float ThrowMS { get; set; }
    public float LoftDeg { get; set; }
    /// <summary>How long the hands are busy with it (applying a heal, laying a mine, winding up a spell).</summary>
    public float CastS { get; set; }
    /// <summary>From letting go of it to its working.</summary>
    public float DelayS { get; set; }
}

public static class DeliveryKinds
{
    public const string Hitscan = "hitscan", Projectile = "projectile", ArcThrow = "arc_throw", Melee = "melee", Cone = "cone", Line = "line",
        GroundAoe = "ground_aoe", Self = "self", Ally = "ally", Place = "place", Structure = "structure", GrabHold = "grab_hold", Passive = "passive";
}

/// <summary>What a kit entry costs to use, and how soon it can be used again.</summary>
public sealed class ResourceCostSpec
{
    /// <summary>One of <see cref="CostKinds"/>: what runs out.</summary>
    public string Kind { get; set; } = CostKinds.Ammo;
    /// <summary>Rounds in a full magazine, how long a new one takes, and how fast they go.</summary>
    public int Mag { get; set; }
    public float ReloadS { get; set; }
    public float RoundsPerS { get; set; }
    /// <summary>Of the pool <see cref="Kind"/> names, for one use (<see cref="ResourceRecord"/> says how much there is).</summary>
    public float Cost { get; set; }
    /// <summary>Seconds after one use before the next.</summary>
    public float CooldownS { get; set; }
    /// <summary>Uses per life; 0 for no limit.</summary>
    public int Count { get; set; }
    /// <summary>The most of these one player may have laid at once; 0 for no limit.</summary>
    public int MaxPlaced { get; set; }
    /// <summary>Optional vertical muzzle kick per shot, degrees (0 = unspecified / none).</summary>
    public float RecoilPitchDeg { get; set; }
    /// <summary>Optional horizontal muzzle kick sigma per shot, degrees (0 = unspecified / none).</summary>
    public float RecoilYawDeg { get; set; }
    /// <summary>Optional recoil recovery time constant, seconds (0 = default 0.25 s).</summary>
    public float RecoilRecoverS { get; set; }
}

public static class CostKinds
{
    public const string Ammo = "ammo", Cooldown = "cooldown", Heat = "heat", Mana = "mana", Energy = "energy", Nitro = "nitro", Charges = "charges";
}

/// <summary>One thing a kit entry does to what it reaches.</summary>
public sealed class EffectSpec
{
    /// <summary>One of <see cref="EffectKinds"/>. Another word is no error: a brain that does not know it leaves that effect out of its reckoning.</summary>
    public string Kind { get; set; } = "";
    /// <summary>How much, in the game's own units (damage, health, metres of a knock); 0: the game does not say.</summary>
    public float Amount { get; set; }
    /// <summary>How much as a share, 0 to 1: of full health for a heal, of speed taken for a slow.</summary>
    public float Share { get; set; }
    /// <summary>How long it takes or lasts: a heal given over time, a cloud's life, a blinding, a stun.</summary>
    public float DurationS { get; set; }
    /// <summary>What it is meant for: any of "person", "vehicle", "structure", "minion". Null: the game does not say; empty: nothing the brain should count on.</summary>
    public List<string>? Targets { get; set; }
}

public static class EffectKinds
{
    /// <summary>Hurts. From gear that is thrown, fired or laid it is a blast that hurts everyone near, out to <see cref="DeliverySpec.BlastM"/>.</summary>
    public const string Damage = "damage";
    public const string Heal = "heal", Revive = "revive", Repair = "repair", Smoke = "smoke", Blind = "blind", Gas = "gas", Reveal = "reveal", Jam = "jam",
        Recall = "recall", Stun = "stun", Slow = "slow", Silence = "silence", Root = "root", Knockback = "knockback", Shield = "shield",
        SpeedBoost = "speed_boost", TriggerSwitch = "trigger_switch";
    /// <summary>Refills the ammunition of whoever stands within <see cref="DeliverySpec.AreaM"/>: not carried, but what a <c>pickup</c> entity holds; the pickup's team may use it (255 anyone).</summary>
    public const string Resupply = "resupply";
    /// <summary>Lets whoever stands within <see cref="DeliverySpec.AreaM"/> buy: held by a <c>pickup</c> entity as <see cref="Resupply"/> is. A game with an in-match shop and no such place sells anywhere.</summary>
    public const string Shop = "shop";
    /// <summary>A leader's: sends a unit to an objective or a target (<see cref="OrderKinds"/>).</summary>
    public const string Order = "order";
}

/// <summary>
/// What a leader's ability has besides (spec 6.5). Using one is a <see cref="CommandRecord"/> whose
/// <see cref="CommandRecord.Kind"/> is <see cref="CommandKind.Ability"/> and whose <see cref="CommandRecord.Id"/> is the entry's
/// <see cref="KitEntrySpec.Id"/>. The body applies the game's rules (rank, side, cooldowns) and silently refuses what they
/// refuse; what it does arrives back as events: an <c>order</c> event for an order or a reveal, a <c>strike</c> event when a
/// strike is called, and <c>explosion</c> or <c>damage</c> events where it lands. The entry's effect says which it is:
/// <see cref="EffectKinds.Order"/>, <see cref="EffectKinds.Reveal"/> (an enemy marked for the unit) or
/// <see cref="EffectKinds.Damage"/> (a strike, which goes on for the effect's <see cref="EffectSpec.DurationS"/>).
/// </summary>
public sealed class LeaderSpec
{
    /// <summary>The lowest rank that has it: 1 squad leader, 2 platoon leader, 3 commander (<see cref="Ranks"/>).</summary>
    public int Rank { get; set; } = 1;
    /// <summary>The teams that have it; null or empty for every team.</summary>
    public List<int>? Teams { get; set; }
    /// <summary>What the leader names: "objective", "entity" or "point".</summary>
    public string Target { get; set; } = "";
    /// <summary>A strike's or a reveal's radius, metres: where it hurts, or what it shows.</summary>
    public float RadiusM { get; set; }
    /// <summary>A strike: seconds from the call to the first blast.</summary>
    public float DelayS { get; set; }
    /// <summary>A strike's damage at its centre, in the game's health units (a full person is 100); for judging, not exact.</summary>
    public float Damage { get; set; }
}
