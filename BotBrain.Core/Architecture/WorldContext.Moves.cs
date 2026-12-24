using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal MovesTuning MovesT => Tuning.Moves;

    internal void LookAlong(ref Intent want, Vector3 to, in EntityRecord me)
    {
        want.HasLook = true;
        want.LookPoint = new Vector3(to.X, to.Y, MathF.Max(to.Z, me.Z) + EyeHeight);
    }
}
