using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Plans (ShooterModule.Plans.cs) where the objective is a zone to stand in. Until
/// 2026-12-23 there were none: everybody stood in the circle. Its crew holds
/// the zone; the rest may keep the ground round it, cut off the way to it or go
/// looking for a fight, as long as somebody is in it.
/// </summary>
internal sealed partial class ShooterModule
{
    private bool ZoneToTake(Agent a) => _zones[a.Objectives.Zone].Owner != a.Team;

    /// <summary>How many others of its side are in, or at the edge of, the zone it plays.</summary>
    private int ZoneCrew(Agent a)
    {
        ref readonly Zone zone = ref _zones[a.Objectives.Zone];
        float reach = zone.Radius * 1.2f;
        int crew = 0;
        foreach (Agent m in _agents)
            if (m != a && m.Alive && m.Team == a.Team && m.EntityIndex >= 0 && Vector2.DistanceSquared(PositionOf(m.EntityIndex), zone.Position) < reach * reach)
                crew++;
        return crew;
    }

    /// <summary>The zone is not its side's and nobody is on it: that comes before any plan.</summary>
    private bool ZoneCallsBack(Agent a) => ZoneToTake(a) && ZoneCrew(a) == 0;

    /// <summary>Whether the zone can spare it: somebody else is on it, and not too many are off already.</summary>
    private bool MayLeaveZone(Agent a)
    {
        if (ZoneCrew(a) < (ZoneToTake(a) ? 2 : 1))
            return false;
        int side = 0, away = 0;
        foreach (Agent m in _agents)
        {
            if (m.Team != a.Team)
                continue;
            side++;
            if (m != a && m.Objectives.Zone == a.Objectives.Zone && PlanAway(m))
                away++;
        }
        return away + 1 <= PlanT.ZoneAwayShare * side;
    }

    /// <summary>A place to keep an eye on the zone from: on the ways round it, outside it.</summary>
    private bool RoundTheZone(Agent a, Vector2 position, out Vector2 to, out float z)
    {
        ref readonly Zone zone = ref _zones[a.Objectives.Zone];
        if (RoamPointNear(a, zone.Position, zone.Radius, zone.Radius + Scaled(45f), position, out to, out z))
            return true;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            float yaw = IndivRange(a, -MathF.PI, MathF.PI), off = zone.Radius * IndivRange(a, 1.2f, 2.5f);
            if (!Nav.MapSnapToFloor(new Vector3(zone.Position + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * off, zone.Height), out Vector3 floor))
                continue;
            (to, z) = (Flat(floor), floor.Z);
            return true;
        }
        return false;
    }

    /// <summary>How much of the zone's pull is left with the plan it is on; more when the plan is the zone.</summary>
    private float ZonePlanMult(Agent a) => !Mind.PlansOn || !Ctx.PlaysZone(a) ? 1f
        : a.Plan.Kind == PlanKind.Take ? 1.35f
        : (PlanAway(a) || a.Plan.Kind == PlanKind.StickWith) && a.Hunting.Reason == HuntReason.Plan && !ZoneCallsBack(a) ? PlanT.AwayObjective
        : 1f;

    /// <summary>The zone changed hands: those who were set on it are done.</summary>
    internal void ZoneTaken(int zone, int owner)
    {
        if (!Mind.PlansOn)
            return;
        foreach (Agent a in _agents)
            if (a.Plan.Kind == PlanKind.Take && a.Objectives.Zone == zone && a.Team == owner)
                Mind.PlanDone(a, "took it");
    }
}
