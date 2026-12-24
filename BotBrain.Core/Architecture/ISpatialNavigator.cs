using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

/// <summary>
/// What the brain asks of the ground it plays on (V2-B). Positions are metres, z up. The answers take in what stands or has
/// fallen by now and, where a team is given, the ground it may walk on. A game on another kind of ground (planes of a side
/// view) brings its own; <see cref="NavigationSystem"/> answers from a <see cref="GridMap"/>.
/// </summary>
internal interface ISpatialNavigator
{
    /// <summary>The way to a place from anywhere, for the many who go there.</summary>
    FlowField MapBuildFlowField(Vector3 target);
    /// <summary>One way from here to there, into <paramref name="path"/>; false when none was found within <paramref name="maxNodes"/>.</summary>
    bool MapFindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, bool allowBreachable = false, int team = WorldContext.NoTeam);
    /// <summary>Whether one can walk straight from a to b.</summary>
    bool MapClearPath(Vector3 a, Vector3 b, int team = WorldContext.NoTeam);
    bool MapLineOfSight(Vector3 a, Vector3 b);
    /// <summary>How far one sees along a direction, at most <paramref name="maxDistance"/>.</summary>
    float MapRaycast(Vector3 origin, Vector3 direction, float maxDistance);
    bool MapOpenLine(Vector3 a, Vector3 b);
    bool MapStandable(Vector3 feet, int team = WorldContext.NoTeam);
    bool MapOnFloor(Vector3 feet);
    bool MapSnapToFloor(Vector3 point, out Vector3 floor);
}
