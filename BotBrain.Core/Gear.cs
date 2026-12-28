using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>How a gear item is used (the manifest's <c>use</c>, equipment vocabulary 2026-11-22).</summary>
internal enum GearUse : byte
{
    None,
    Throw,
    AimFire,
    Self,
    Ally,
    Place,
    Structure,
    Passive,
}

/// <summary>What a gear item does (the manifest's <c>effects</c>).</summary>
[Flags]
internal enum GearEffect : ushort
{
    None = 0,
    Blast = 1,
    Smoke = 2,
    Blind = 4,
    Gas = 8,
    Heal = 16,
    Revive = 32,
    Repair = 64,
    Reveal = 128,
    Jam = 256,
    Resupply = 512,
}

/// <summary>
/// One gear item as the brain understands it: its use, its effects and its
/// numbers, nothing else. The brain never sees an item's name.
/// </summary>
internal sealed class GearItem
{
    public required int Id;
    public required ItemSpec Spec;
    public GearUse Use;
    public GearEffect Effects;

    public static GearUse ParseUse(string? use) => use switch
    {
        "throw" => GearUse.Throw,
        "aim_fire" => GearUse.AimFire,
        "self" => GearUse.Self,
        "ally" => GearUse.Ally,
        "place" => GearUse.Place,
        "structure" => GearUse.Structure,
        "passive" => GearUse.Passive,
        _ => GearUse.None,
    };

    public static GearEffect ParseEffects(IEnumerable<string>? effects)
    {
        GearEffect all = GearEffect.None;
        foreach (string e in effects ?? [])
        {
            all |= e switch
            {
                "blast" => GearEffect.Blast,
                "smoke" => GearEffect.Smoke,
                "blind" => GearEffect.Blind,
                "gas" => GearEffect.Gas,
                "heal" => GearEffect.Heal,
                "revive" => GearEffect.Revive,
                "repair" => GearEffect.Repair,
                "reveal" => GearEffect.Reveal,
                "jam" => GearEffect.Jam,
                "resupply" => GearEffect.Resupply,
                _ => GearEffect.None,
            };
        }
        return all;
    }

    /// <summary>The gear among a game's items, by id; guns (no use) are left out.</summary>
    public static Dictionary<int, GearItem> Of(IEnumerable<ItemSpec> declared)
    {
        Dictionary<int, GearItem> items = [];
        foreach (ItemSpec spec in declared)
        {
            GearUse use = ParseUse(spec.Use);
            if (use == GearUse.None)
                continue;
            items[spec.Id] = new GearItem { Id = spec.Id, Spec = spec, Use = use, Effects = ParseEffects(spec.Effects) };
        }
        return items;
    }
}

/// <summary>
/// A bot's gear habits (latent traits such as Boldness and Discipline are
/// centred on 0 with a spread of about 1; Aggression and Nerve are 0 to 1): how it tends to use what it carries. Derived from
/// the persona with <see cref="Persona.Constant"/> (indices 40–49), so no
/// random stream any older skill reads moves, and a body can work out the
/// same habits from the same persona (a body may buy a medic's skills by
/// them). Every number here is a [guess] at people, until
/// recordings give rates ("Tells to measure").
/// </summary>
public readonly record struct GearHabits(
    float HealAt, float SafeAfter, float HealHesitation, float OpenHealer, float ForgetChance,
    float Medic, float Engineer, float Thrower, float Smoker, float LoadoutLoyalty, float UnderFire)
{
    /// <param name="savvy">
    /// The decision skill (<see cref="Persona.Savvy"/>), 0 with K3 off. Veterans
    /// look after their health (2026-11-29: "if they are aggressively
    /// healing then it would be harder to survive"): they patch up after every
    /// fight, even lightly hurt, at the first lull, without fumbling, and hardly
    /// ever in the open or forget the kit. Rookies keep the temperament-only
    /// habits below, mistakes and all. Each term is 0 at savvy 0 [guess at sizes].
    /// </param>
    public static GearHabits Of(Persona p, float savvy = 0f)
    {
        ulong s = p.Seed;
        float v = Math.Clamp(savvy, 0f, 1f);
        // Cautious players patch up early, the bold run on low health [guess: 35–75% of full].
        float healAt = Math.Clamp(PersonaHash.Float(s, "gear_heal_at", 0.42f, 0.62f) - 0.06f * p.Boldness + 0.08f * (0.5f - p.Nerve), 0.3f, 0.78f);
        // How long after the last hit before it feels safe to stop and heal: disciplined
        // players wait for a real lull, impatient ones go at the first gap [guess: 1–4.5 s].
        float safeAfter = Math.Clamp(PersonaHash.Float(s, "gear_safe_after", 1.2f, 3.2f) + 0.5f * p.Discipline - 1.5f * (p.Aggression - 0.55f), 0.8f, 4.5f);
        // The beat between "I should heal" and pressing the button.
        float hesitation = PersonaHash.Float(s, "gear_hesitation", 0.25f, 1.4f);
        // Healing in the open, under fire, when low: a known human mistake, by temperament.
        float openHealer = Math.Clamp(PersonaHash.Float(s, "gear_open_healer", 0f, 0.2f) - 0.06f * p.Discipline + 0.04f * p.Boldness, 0f, 0.4f);
        // Whole lives where the gear never comes out at all [guess: 3–18% of lives].
        float forget = Math.Clamp(PersonaHash.Float(s, "gear_forget", 0.03f, 0.12f) - 0.025f * p.Discipline, 0.01f, 0.18f);
        // Medic, engineer, thrower and smoker habits shaped by archetype + temperament [guess].
        bool breacher = p.Archetype == PlayArchetype.Breacher;
        float medic = Math.Clamp(PersonaHash.Float(s, "gear_medic", 0f, 1f) * 0.8f
            + (p.Archetype == PlayArchetype.Medic ? 0.65f : breacher ? 0.20f : 0f)
            + 0.08f * p.Patience - 0.3f * (p.Aggression - 0.55f), 0f, 1f);
        if (p.Archetype == PlayArchetype.Medic)
            medic = MathF.Max(medic, 0.78f);
        float engineer = Math.Clamp(PersonaHash.Float(s, "gear_engineer", 0f, 1f) * 0.8f
            + (p.Archetype == PlayArchetype.Gearhead ? 0.65f : breacher ? 0.25f : 0f), 0f, 1f);
        if (p.Archetype == PlayArchetype.Gearhead)
            engineer = MathF.Max(engineer, 0.78f);
        float thrower = Math.Clamp(PersonaHash.Float(s, "gear_thrower", 0f, 1f) * 0.7f
            + (p.Archetype == PlayArchetype.Menace ? 0.55f : breacher ? 0.25f : 0f)
            + 0.6f * (p.Aggression - 0.55f) + 0.05f * p.Boldness + 0.15f, 0f, 1f);
        if (p.Archetype == PlayArchetype.Menace)
            thrower = MathF.Max(thrower, 0.80f);
        float smoker = Math.Clamp(PersonaHash.Float(s, "gear_smoker", 0f, 1f) * 0.8f
            + (p.Archetype is PlayArchetype.Medic or PlayArchetype.Breacher ? 0.25f : 0f), 0f, 1f);
        // How often it keeps the same loadout at a respawn [guess: 60–95%].
        float loyalty = Math.Clamp(PersonaHash.Float(s, "gear_loyalty", 0.6f, 0.95f) + 0.03f * p.Discipline, 0.5f, 0.97f);
        // A medic who goes in for the downed while the shooting is still on, or one who waits for it to stop.
        float underFire = Math.Clamp(PersonaHash.Float(s, "gear_under_fire", 0.1f, 0.6f)
            + (p.Archetype == PlayArchetype.Medic ? 0.20f : 0f)
            + 0.15f * p.Boldness + 0.4f * (p.Aggression - 0.55f), 0.05f, 0.95f);
        if (p.Archetype == PlayArchetype.Duelist)
        {
            healAt = MathF.Max(healAt, 0.65f);
            safeAfter *= 0.75f;
            openHealer *= 0.30f;
        }
        if (v > 0f)
        {
            healAt = Math.Clamp(healAt + 0.3f * v, 0.3f, 0.9f);   // a veteran (v ~0.6) tops up from ~80%
            safeAfter = MathF.Max(0.6f, safeAfter * (1f - 0.55f * v));
            hesitation *= 1f - 0.6f * v;
            openHealer *= 1f - v;
            forget *= 1f - 0.85f * v;
        }
        return new GearHabits(healAt, safeAfter, hesitation, openHealer, forget, medic, engineer, thrower, smoker, loyalty, underFire);
    }
}

/// <summary>
/// What a loadout says the player is for. Derived only from the manifest's item classes, ranges,
/// uses and effects — never a game name. Every number is a [guess] until the
/// dossier benchmarks and play settle them.
/// </summary>
internal enum KitRole : byte
{
    /// <summary>No strong lean: the style decides.</summary>
    Generalist,
    /// <summary>A long-range primary: far fight range, a vantage, off the objective.</summary>
    Marksman,
    /// <summary>A close primary, kill-first: close range, hunts its moments.</summary>
    Brawler,
    /// <summary>A close primary, objective-first: fights at the objective and trades itself for the cap.</summary>
    Breacher,
    /// <summary>Carries healing or repair: support leads the kills.</summary>
    Supporter,
}

/// <summary>
/// The brain's read of the chosen kit. <see cref="PreferredRange"/> 0 means
/// the style's own range; the multipliers are 1 when the kit leaves that
/// decision alone.
/// </summary>
internal readonly record struct KitProfile(
    KitRole Role, float PreferredRange, float Camp, float Objective, float Hunt, float Support, bool Mobile)
{
    public static readonly KitProfile Neutral = new(KitRole.Generalist, 0f, 1f, 1f, 1f, 1f, true);
}

/// <summary>One item a bot carries this life, with what is left of it.</summary>
internal struct CarriedGear
{
    public GearItem Item;
    /// <summary>Uses left this life; -1 for no limit.</summary>
    public int Left;
    /// <summary>Not before this (the brain's own tally of the cooldown).</summary>
    public double ReadyAt;
    /// <summary>Its byte in <see cref="AgentRecord.Cooldowns"/>.</summary>
    public int CooldownIndex;
}

/// <summary>An agent's gear: the loadout it chose, what it carries this life, and what it is doing with it.</summary>
internal sealed class GearState
{
    public GearHabits Habits;
    /// <summary>The loadout option picked at the last choice (-1 none), and the options last offered.</summary>
    public int Loadout = -1;
    public List<ChoiceOption> Offered = [];
    /// <summary>What the chosen loadout makes this bot for.</summary>
    public KitProfile Kit = KitProfile.Neutral;
    public readonly List<CarriedGear> Carried = [];
    /// <summary>Effects this seat cannot get from what it carries (the offer's <c>without</c>).</summary>
    public GearEffect Without;
    /// <summary>This life it forgot its gear altogether (a human mistake).</summary>
    public bool Forgot;
    /// <summary>The hands are busy with an item until then.</summary>
    public double BusyUntil;
    public GearEffect BusyWith;
    /// <summary>Since when a heal has been wanted (the hesitation clock), NaN for not now.</summary>
    public double HealWantSince = double.NaN;
    /// <summary>This low spell's one roll for healing in the fight (the open-healer mistake), and its outcome.</summary>
    public bool OpenRolled, OpenAllowed;
    /// <summary>Blinded by a flash until then; since when a danger nearby has been in view (NaN none).</summary>
    public double BlindUntil, DodgeSince = double.NaN;
    /// <summary>Getting clear (2026-11-26 follow-up): when it next looks for a danger, the direction it committed to, until when it runs that way, the danger it is reacting to, and whether it is moving clear now. A person sees one grenade and moves once, not every grenade every tick.</summary>
    public double DodgeCheckAt, DodgeUntil;
    public System.Numerics.Vector2 DodgeDir;
    public uint DodgeEntity;
    public bool Dodging;
    /// <summary>Throws: when it next considers one, the item being lined up (-1 none), where, and until when it turns to face it; when it next thinks of laying a mine.</summary>
    public double NextThrowAt, ThrowAimUntil, NextMineAt;
    public int ThrowItem = -1;
    public System.Numerics.Vector3 ThrowAt;
    /// <summary>What the item being lined up is aimed at, for the brain's own count (ShooterModule.Gear.Throw.cs's BlastAim, as a byte).</summary>
    public byte ThrowAimKind;
    /// <summary>A launcher raised (item 5): which (-1 none), at whom, where it aims, since when raised, until when it gives up, until when the trigger is held; when it next considers one.</summary>
    public int RocketItem = -1;
    public uint RocketEntity;
    public System.Numerics.Vector3 RocketAt;
    /// <summary>This shot's miss at a person (2026-12-15): where the hands put it off the point, drawn once per raise.</summary>
    public System.Numerics.Vector3 RocketMiss;
    public double RocketRaisedAt, RocketUntil, RocketFireUntil, NextRocketAt;
    public bool RocketHeld;
    /// <summary>A command to send with this tick's controls.</summary>
    public bool HasCommand;
    public CommandRecord Command;
    public Rng Rng;

    public bool Busy(double now) => now < BusyUntil;
}
