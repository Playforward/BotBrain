using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal PlansTuning PlanT => Tuning.Individuality.Plans;

    internal const int PlanKinds = 13;
}
