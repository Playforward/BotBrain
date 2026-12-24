using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Each side's own ground (2026-12-23, <see cref="SpaceSpec.PlayAreas"/>). A game may hold a side's players to a part of
/// the level: they cannot step out of it, whatever lies there. Before the brain was told, its routes led across the
/// border and bots pushed at it, on one of MAG's levels for up to 18 minutes. Now a side with ground of its own has its
/// own view of the floor (<see cref="NavOverlay.SnapshotFor"/>) and its own walking fields to every objective, zone and
/// roam point. A game that says nothing of it, and a side whose ground is the whole map, share the map's as before.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>
    /// Its objective lies outside its own ground: it holds the near side of the border, about the nearest place it can
    /// walk to, and looks over at it. False for an objective in its own ground, and where there is nowhere to stand.
    /// </summary>
    private bool HoldsBorder(Agent a, ref EntityRecord me, Vector2 position)
    {
        ref Site s = ref _sites[a.Objectives.Site];
        if (Nav.SideFieldSets.Count == 0 || !Nav.SideFieldSets.ContainsKey(a.Team) || Nav.InPlayArea(a.Team, s.Stand))
            return false;
        FlowField to = Nav.SiteFlow(a.Objectives.Site, a.Team);
        if (!float.IsFinite(to.DistanceFrom(new Vector3(position, me.Z))))
            return false;
        if (!a.Line.There || a.Line.Site >= 0 || _now >= a.Line.Until || Vector2.DistanceSquared(a.Line.By, to.Target) > 1f)
        {
            if (_now < a.Line.Until && !a.Line.There)
                return false; // found nowhere a moment ago
            Vector3 by = new(to.Target, to.TargetHeight);
            Vector2 back = position - to.Target;
            if (!PickPlaceBy(a, position, by, me.Z, 2f, 14f + 22f * a.Mind.Restless, MathF.Atan2(back.Y, back.X), 1.6f))
            {
                Nav.LeaveFirstLine(a);
                a.Line.Until = _now + 5;
                return false;
            }
            a.Line.There = true;
            a.Line.Site = -1;
            a.Line.By = to.Target;
            a.Nav.HasSteer = false;
        }
        return AtItsPlace(a, ref me, position, s.Position, Vector2.Distance(position, to.Target));
    }
}
