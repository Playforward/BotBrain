using System.Numerics;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>Where the fight was last known, per team, however long ago: boredom's pull needs somewhere to go. Contacts themselves expire after 60 s (ShooterModule.Roaming.cs), too fast for a quiet stretch to aim at.</summary>
    internal readonly Vector2[] LastFight = new Vector2[256];
    internal readonly double[] LastFightAt = new double[256];
}
