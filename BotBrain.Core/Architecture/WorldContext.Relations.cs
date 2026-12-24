using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal readonly Dictionary<byte, float> TeamScores = [];

    internal enum RelationKind : byte
    {
        Friend,
        Anger,
        Respect,
    }
    /// <summary>The assist ring kept on a bot victim, entries [guess].</summary>
    internal const int RecentDamageSlots = 4;
    /// <summary>A party is seeded high at the match's start [guess].</summary>
    internal const float PartySeedFriend = 0.7f;
    /// <summary>Relationship triggers: savior bonus, vehicle repair/crew bonds, human gesture bond, vehicle steal friction [guess].</summary>
    internal const double SaviorWindow = 2.5, RepairBondCooldown = 15.0, CrewBondMinSeatS = 10.0, CrewBondCooldown = 20.0;

    // ---- The play effects' thresholds. ----
    /// <summary>The anger at which an edge is "strong": the nemesis threshold for the respawn hunt and the avoidance [guess].</summary>
    internal const float StrongAnger = 0.5f;
}
