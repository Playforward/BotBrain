using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Squad lanes (2026-12-04, agreed with the owner: "Yes squad lanes"). A body
/// may say whose area an objective is (<see cref="ObjectiveInfo.Squads"/>, the
/// body's squad numbers). A squad with an area keeps to it: its leader marks
/// and orders only there while anything there needs doing, and its members
/// work, repair and blow things there first. The owner, live on a Domination
/// match: "each platoon / squad has its own area of interest and their own
/// bunker to spawn and defend at"; leaders had sent squads across the map.
/// Without the field nothing changes.
/// </summary>
public sealed partial class World
{
    /// <summary>A member's weight for its own squad's objectives and structures, and for others' [guess].</summary>
    private const float InLaneWeight = 3f, OutOfLaneWeight = 0.1f;
    /// <summary>A leader's, for picking another squad's objective while its own has something to do [guess].</summary>
    private const float LeaderOutOfLane = 0.05f;

    /// <summary>The body's squad numbers any objective or structure names: the squads that have an area.</summary>
    private readonly HashSet<int> _laneSquads = [];

    private void SetLanes(ObjectivesMessage message)
    {
        _laneSquads.Clear();
        foreach (ObjectiveInfo o in message.Objectives)
            if (o.Squads is { } squads)
                _laneSquads.UnionWith(squads);
    }

    /// <summary>The body's number for a squad that has an area, -1 for one that has none.</summary>
    private int LaneOf(Squad s) => s.BodyId >= 0 && _laneSquads.Contains(s.BodyId) ? s.BodyId : -1;

    private int LaneOf(Agent a) => !a.LoneWolf && (uint)a.Squad < (uint)_squads.Count ? LaneOf(_squads[a.Squad]) : -1;

    /// <summary>Whether something with these squads is in a lane's area (anything is, for no lane, and anything no squad's).</summary>
    private static bool InLane(int lane, int[]? squads) => lane < 0 || squads is null || Array.IndexOf(squads, lane) >= 0;

    /// <summary>A member's weight for something with these squads: its own lane's up, others' down, 1 with no lanes.</summary>
    private float LaneWeight(Agent a, int[]? squads)
    {
        int lane = LaneOf(a);
        if (lane < 0 || squads is null)
            return 1f;
        return Array.IndexOf(squads, lane) >= 0 ? InLaneWeight : OutOfLaneWeight;
    }
}
