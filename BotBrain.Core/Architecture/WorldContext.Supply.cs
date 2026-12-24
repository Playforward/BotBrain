using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>The manifest's items, as the body described them.</summary>
    internal List<ItemSpec> ManifestItems = [];
    /// <summary>After a swap, how long the body's rounds may still be the other gun's, seconds [guess].</summary>
    internal const float SwapSettleS = 1.5f;

    /// <summary>
    /// No rounds at all and nothing to fall back on: the gun in its hands is
    /// empty with no reserve, and there is no sidearm to swap to (the game
    /// has no swap, it is on the sidearm already, or the sidearm was seen
    /// dry this life). Only once it has carried rounds this life, so a body
    /// that sends no ammunition never reads as dry.
    /// </summary>
    internal bool OutOfRounds(Agent a)
    {
        if (a.Supply.ReserveFull <= 0 || a.Ammo != 0 || a.Reserve != 0)
            return false;
        if (BitSwapWeapon == 0)
            return true;
        return a.Combat.UsingSidearm ? Now >= a.Combat.SwapWeaponUntil + SwapSettleS : a.Supply.SidearmDry;
    }
}
