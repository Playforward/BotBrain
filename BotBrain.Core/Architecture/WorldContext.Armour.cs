using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>Repair-site numbers from here on name a vehicle (the rest a structure, ShooterModule.Gear.cs).</summary>
    internal const int VehicleSiteBase = 1 << 20;

    /// <summary>The vehicle's health as a share, NaN when the body does not say (255).</summary>
    internal float VehicleHealth(VehicleState v)
    {
        byte h = Entities[v.EntityIndex].Health;
        return h == 255 ? float.NaN : h / 254f;
    }

    internal bool HostileTo(byte team, byte other) => Hostile[team * 256 + other];
}
