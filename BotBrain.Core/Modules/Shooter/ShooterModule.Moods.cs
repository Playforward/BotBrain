using System.Numerics;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    /// <summary>The bored push's reach around the last known fight, metres [guess], and how far out an odd far leg goes at least.</summary>
    internal const float BoredPushReach = 80f, BoredFarLeg = 60f;
}
