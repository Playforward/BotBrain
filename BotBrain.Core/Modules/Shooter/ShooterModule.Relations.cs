using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    /// <summary>Avenging a death bonds the avenger to the fallen [guess].</summary>
    internal const float AvengeBond = 0.15f;
    internal const float RepairBondFriend = 0.20f, CrewBondFriend = 0.15f, GestureBondFriend = 0.15f;
    internal const float StrongRespect = 0.35f;
    /// <summary>A strong non-party friend's avenge weight: chance = friendship × this, from this much friendship up [guess].</summary>
    internal const float AvengeFriendFloor = 0.35f, AvengeFriendWeight = 0.6f;
}
