using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class NavigationSystem
{
    /// <summary>The map's interest points, each with a route field, built the first time anyone needs them.</summary>
    internal bool EnsureRoamFields()
    {
        if (Ctx.RoamFlow is not null)
            return Ctx.RoamFlow.Length > 0;
        long start = Stopwatch.GetTimestamp();
        // Not inside a one-way pocket (GridMap.InOneWayPocket): every route leads in and none out (2026-12-14).
        _roamPoints = [.. _map.PointsOf(MapPointKind.Interest).Where(p => !_map.InOneWayPocket(p.Position))];
        // One field per core: each a walk over the whole map, each into its own slot.
        FlowField[] roamFlow = new FlowField[_roamPoints.Length];
        NavOverlaySnapshot? snap = NavOverlay;
        Parallel.For(0, roamFlow.Length, i => roamFlow[i] = _map.BuildFlowField(_map.PointAt(_roamPoints[i]), snap));
        Ctx.RoamFlow = roamFlow;
        BuildSideRoams();
        Stats.FlowFieldMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return Ctx.RoamFlow.Length > 0;
    }
}
