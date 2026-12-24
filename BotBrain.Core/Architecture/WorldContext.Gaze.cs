using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>Steepest a look outside a fight goes, radians (about 29°).</summary>
    internal const float MaxGazePitch = 0.5f;

    /// <summary>A look point 20 m out along a yaw and pitch from the bot's eye.</summary>
    internal Vector3 LookAlong(Vector2 position, float z, float yaw, float pitch) =>
        new(position + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * 20f, z + EyeHeight + MathF.Tan(pitch) * 20f);
}
