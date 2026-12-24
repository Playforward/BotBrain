using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>Handling for a vehicle class whose body gives none.</summary>
    private static readonly DriveSpec DefaultDrive = new();

    internal DriveSpec DriveOf(VehicleClass c) => c.Spec.Drive ?? DefaultDrive;

    internal float VehicleSpeed(VehicleState v)
    {
        ref EntityRecord e = ref Entities[v.EntityIndex];
        return MathF.Sqrt(e.Vx * e.Vx + e.Vy * e.Vy);
    }

    internal static Vector2 Flat(float x, float y) => new(x, y);
}
