using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Being shot at: the senses and the first reaction, whoever fires and from
/// however far. What a bot then does about it, going after them, going round or
/// carrying on, is its own temper's business, in the grudges (MindSystem.Relations.cs),
/// the hunts (ShooterModule.Roaming.cs) and the ways it takes (NavigationSystem.Routes.cs).
/// <para>A hit or a bullet close by says where to look and that there is someone to
/// find, so whoever fired it is made out much sooner than a stranger once the eyes
/// are on them, even past the usual view range. Ground where its side has just
/// been falling is known to the whole side, and minded as each one minds danger.</para>
/// <para>All sizes [guess]. With <c>perception.under_fire</c> off nothing here runs.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>
    /// Hit by someone it cannot see and is too far from to answer: it mostly gets out
    /// of the line at once, the bold a little less often.
    /// </summary>
    private void HitFromAfar(Agent a, uint shooter, Vector3 from, bool sees)
    {
        if (!SeeT.UnderFire || sees || a.Vehicle.Mode != ControlMode.FootShooter || a.Combat.HasCover || a.Objectives.Interacting || _now < a.Combat.CoverSearchAt
            || Vector2.Distance(PositionOf(a.EntityIndex), Flat(from)) < Ctx.ByHeldGun(_entities[a.EntityIndex], a.Mind.HoldFireRange))
            return;
        if (a.Mind.OwnUnit("out_of_line", (int)(_now * 2)) < 0.95f - 0.35f * a.Mind.Aggression)
            TakeCoverFrom(a, from, shooter);
    }
}
