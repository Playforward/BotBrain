using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// How tall this game's people are: where they look from and where their middle
/// is, metres above the floor. A crosshair laid on a standing chest passes over
/// someone crouched and far over someone prone, and a bot that is down itself
/// shoots from lower than one on its feet.
/// </summary>
internal readonly record struct BodyHeights(float Eye, float Chest)
{
    /// <summary>A body whose game does not say how tall it is.</summary>
    public static readonly BodyHeights Usual = new(1.6f, 1.2f);

    /// <summary>Middle of the body and the gun above the floor, crouched and prone, of a usual body [guess].</summary>
    private const float CrouchAim = 0.8f, ProneAim = 0.22f, CrouchGun = 1.1f, ProneGun = 0.35f;

    /// <summary>The game's own, and what it leaves out in a usual body's proportions.</summary>
    public static BodyHeights Of(BodySpec? body)
    {
        if (body is not { EyeM: > 0 })
            return Usual;
        return new BodyHeights(body.EyeM, body.ChestM > 0 ? body.ChestM : Usual.Chest / Usual.Eye * body.EyeM);
    }

    private float Size => Eye / Usual.Eye;

    /// <summary>The height to aim at on a body in this posture.</summary>
    public float AimOf(EntityFlags flags) =>
        (flags & (EntityFlags.InSeat | EntityFlags.Airborne)) != 0 ? Chest
        : (flags & EntityFlags.Prone) != 0 ? ProneAim * Size
        : (flags & EntityFlags.Crouched) != 0 ? CrouchAim * Size
        : Chest;

    /// <summary>How high a body in this posture shoots from.</summary>
    public float GunOf(EntityFlags flags) =>
        (flags & (EntityFlags.InSeat | EntityFlags.Airborne)) != 0 ? Eye
        : (flags & EntityFlags.Prone) != 0 ? ProneGun * Size
        : (flags & EntityFlags.Crouched) != 0 ? CrouchGun * Size
        : Eye;
}
