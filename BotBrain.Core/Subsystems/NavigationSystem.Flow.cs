using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class NavigationSystem
{
    internal bool WallClearAt(Vector3 eye, float yaw, float clearanceM)
    {
        Vector3 tip = eye + new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0f) * clearanceM;
        return MapLineOfSight(eye, tip);
    }
}
