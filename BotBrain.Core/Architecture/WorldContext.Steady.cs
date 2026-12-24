using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal SteadinessTuning SteadyT => Tuning.Individuality.Steadiness;
}
