using BotBrain.Protocol;

namespace BotBrain.BodyKit;

/// <summary>
/// An item as a game's data files give it: one flat row of numbers (a profile's guns, the sandbox's <c>--gear</c> and
/// <c>--vehicles</c> files). Never sent: <see cref="ToKit"/> makes the manifest's entry of it. The files' format is the body's own
/// affair, so it stays as it is when the protocol changes.
/// </summary>
public sealed class ItemSheet
{
    public int Id { get; set; }
    public string Class { get; set; } = "";
    public string Fire { get; set; } = "";
    public int Mag { get; set; }
    public float ReloadS { get; set; }
    public float RoundsPerS { get; set; }
    public float[] RangeM { get; set; } = [];
    public float ProjectileMS { get; set; }
    public float BlastM { get; set; }
    /// <summary>How gear is used: "throw", "aim_fire", "self", "ally", "place", "structure" or "passive"; null for a gun, and for what lies about to be stood at.</summary>
    public string? Use { get; set; }
    /// <summary>What gear does: any of "blast", "smoke", "blind", "gas", "heal", "revive", "repair", "reveal", "jam", "resupply".</summary>
    public List<string>? Effects { get; set; }
    public int Count { get; set; }
    public float CooldownS { get; set; }
    /// <summary>Seconds the hands are busy using it, and seconds the effect takes or lasts.</summary>
    public float UseS { get; set; }
    public float EffectS { get; set; }
    public float FuseS { get; set; }
    public float ThrowMS { get; set; }
    public float LoftDeg { get; set; }
    public float BlastHalfM { get; set; }
    public float AreaM { get; set; }
    public float ReachM { get; set; }
    /// <summary>Share of full health one heal gives back, 0 to 1.</summary>
    public float HealShare { get; set; }
    public List<string>? Targets { get; set; }
    public int MaxPlaced { get; set; }
    public float RecoilPitchDeg { get; set; }
    public float RecoilYawDeg { get; set; }
    public float RecoilRecoverS { get; set; }

    public KitEntrySpec ToKit() => new()
    {
        Id = checked((ushort)Id),
        SlotKind = Use == "passive" ? SlotKinds.Passive : Use is not null || Effects is { Count: > 0 } ? SlotKinds.Gear : SlotKinds.Weapon,
        Class = Class,
        Delivery = new DeliverySpec
        {
            Kind = Use switch
            {
                "throw" => DeliveryKinds.ArcThrow,
                "aim_fire" => DeliveryKinds.Projectile,
                "self" => DeliveryKinds.Self,
                "ally" => DeliveryKinds.Ally,
                "place" => DeliveryKinds.Place,
                "structure" => DeliveryKinds.Structure,
                "passive" => DeliveryKinds.Passive,
                null when Effects is { Count: > 0 } => DeliveryKinds.GroundAoe, // a resupply point: it works on whoever stands there
                null => ProjectileMS > 0 ? DeliveryKinds.Projectile : DeliveryKinds.Hitscan,
                _ => throw new InvalidDataException($"item {Id}: no such use as \"{Use}\""),
            },
            Fire = Fire, RangeM = RangeM, ProjectileMS = ProjectileMS, BlastM = BlastM, BlastHalfM = BlastHalfM, AreaM = AreaM, ReachM = ReachM,
            FuseS = FuseS, ThrowMS = ThrowMS, LoftDeg = LoftDeg, CastS = UseS,
        },
        Resource = new ResourceCostSpec
        {
            Kind = Use is null ? CostKinds.Ammo : Count > 0 ? CostKinds.Charges : CostKinds.Cooldown,
            Mag = Mag, ReloadS = ReloadS, RoundsPerS = RoundsPerS, CooldownS = CooldownS, Count = Count, MaxPlaced = MaxPlaced,
            RecoilPitchDeg = RecoilPitchDeg, RecoilYawDeg = RecoilYawDeg, RecoilRecoverS = RecoilRecoverS,
        },
        Effects = [.. (Use is null && Effects is not { Count: > 0 } ? ["blast"] : Effects ?? []).Select(e => new EffectSpec
        {
            Kind = e == "blast" ? EffectKinds.Damage : e, Share = e == "heal" ? HealShare : 0, DurationS = EffectS, Targets = Targets,
        })],
    };
}
