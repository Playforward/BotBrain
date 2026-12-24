using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class PerceptionSystem
{
    /// <summary>How far a team's eyes pick out an enemy vehicle, metres [guess: a vehicle is big and loud].</summary>
    internal float VehicleSpotRange => Scaled(170f);

    /// <summary>Whether this bot itself sees the vehicle: in range and nothing in the way.</summary>
    internal bool SeesVehicle(Agent a, VehicleState v, float range)
    {
        Vector3 eye = Feet(a) + new Vector3(0, 0, EyeHeight), aim = Shooter.VehicleAimPoint(v);
        return Vector3.DistanceSquared(eye, aim) <= range * range && Nav.MapLineOfSight(eye, aim);
    }
}
