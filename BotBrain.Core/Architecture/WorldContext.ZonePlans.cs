using System.Numerics;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal bool PlaysZone(Agent a) => PlanT.Zones && (uint)a.Objectives.Zone < (uint)Zones.Length;
}
