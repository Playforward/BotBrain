using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal FlyingTuning FlyT => Tuning.Flying;
    internal Task<AirMap>? AirMap;
}
