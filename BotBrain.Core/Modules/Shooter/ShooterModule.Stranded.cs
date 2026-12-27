using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    private const double StrandedLookS = 1.0, StrandedPickS = 3.0, GiveUpHoldS = 0.5, GiveUpAgainS = 10.0;
    /// <summary>Its goal found no way within this long: it has none now, seconds [guess].</summary>
    private const double NoWayRecentS = 2.5;
    /// <summary>Got this far: not stranded on the spot any more, metres [guess].</summary>
    private const float StrandedMovedM = 2f;

    /// <summary>
    /// Nobody is left standing where nothing leads on. Off the walkable floor, or on a scrap of it with no way to the main
    /// ground (a roof, a ledge), a bot makes for the nearest place it can get down to, and gives up and comes back in when that
    /// does not free it. On the main ground, with no way to what it wants, it drops that for something it can reach.
    /// Returns true while the escape has the stick. (2026-12-27: fifteen players of one match stood on roofs for up to 22 minutes.)
    /// </summary>
    private bool RunStranded(Agent a, ref EntityRecord me, Vector2 position)
    {
        NavigationTuning t = _tuning.Navigation;
        ref NavState n = ref a.Nav;
        if (!t.StrandedRescue || _map.Nav is not { } nav)
            return false;
        if ((me.Flags & (EntityFlags.InSeat | EntityFlags.Swimming | EntityFlags.Downed)) != 0)
        {
            n.StrandedSince = 0;
            return false;
        }
        if (_now >= n.StrandedLookAt && (me.Flags & EntityFlags.Airborne) == 0)
        {
            n.StrandedLookAt = _now + StrandedLookS;
            Vector3 feet = new(position, me.Z);
            n.StrandedOff = !(nav.PolygonAt(feet, out long polygon, out _) && nav.LeadsToMainGround(polygon));
            bool noWay = n.StrandedShut ? WayToSite(a) is { } way && !float.IsFinite(way.DistanceFrom(feet)) : n.NoWayAt > 0 && _now - n.NoWayAt < NoWayRecentS;
            if (!n.StrandedOff && !noWay)
            {
                n.StrandedSince = 0;
                n.StrandedHasTo = n.StrandedCounted = n.StrandedShut = false;
            }
            else if (n.StrandedSince <= 0)
            {
                n.StrandedSince = n.StrandedStill = _now;
                n.StrandedFrom = position;
            }
            else if (Vector2.Distance(position, n.StrandedFrom) > StrandedMovedM)
            {
                n.StrandedStill = _now;
                n.StrandedFrom = position;
            }
        }
        if (n.StrandedSince <= 0)
            return false;
        // On the main ground there is a way to somewhere: it wants the wrong thing. Once dropped and there is still none, the spot
        // itself is cut off: a shut gate closes whole pieces of floor, and a scrap beside it is left with no way to anything
        // (0.3% of one level's floor, with floor that has a way 0.8-1.5 m off; a bot stood there for a minute).
        if (!n.StrandedOff && !n.StrandedShut)
        {
            if (_now - n.StrandedStill >= t.StrandedEscapeS)
            {
                Stats.StrandedDrops++;
                if (a.Goal == Goal.Objective && a.Objectives.Site >= 0)
                {
                    a.Objectives.NoRouteObjectiveSite = a.Objectives.Site;
                    a.Objectives.NoRouteObjectiveUntil = _now + 2 * t.StrandedRedeployS;
                }
                DropWay(a);
                a.NeedsDecision = true;
                n.StrandedShut = true;
            }
            return false;
        }
        // A fight, or work within reach, comes first: a shut-in floor is where some things are mended and manned.
        if (a.Goal is Goal.Engage or Goal.Repair or Goal.Mount || a.Objectives.Interacting || _now - n.StrandedSince < t.StrandedEscapeS)
            return false;
        if (Ctx.BitGiveUp != 0 && _now - n.StrandedStill >= t.StrandedRedeployS && _now >= n.GiveUpUntil + GiveUpAgainS)
        {
            n.GiveUpUntil = _now + GiveUpHoldS;
            Stats.StrandedRedeploys++;
            a.Trace.Why = "stranded: gives up";
        }
        if (_now >= n.StrandedPickAt)
        {
            n.StrandedPickAt = _now + StrandedPickS;
            Vector2 facing = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
            n.StrandedHasTo = n.StrandedOff
                ? _map.NearestOpenLanding(new Vector3(position, me.Z), t.StrandedReachM, facing, null, out n.StrandedTo, out _)
                : NearestWayOn(a, new Vector3(position, me.Z), out n.StrandedTo);
            if (n.StrandedHasTo && !n.StrandedCounted)
            {
                n.StrandedCounted = true;
                Stats.StrandedEscapes++;
                DropWay(a);
                a.Trace.Why = "stranded: gets down";
            }
        }
        if (!n.StrandedHasTo)
            return false;
        Vector2 to = Flat(n.StrandedTo) - position;
        float distance = to.Length();
        if (distance < 0.2f)
        {
            n.StrandedHasTo = false;
            n.StrandedPickAt = _now + 0.5;
            return false;
        }
        a.Intent.Move = to / distance;
        a.Intent.Speed = 1f;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(Flat(n.StrandedTo), n.StrandedTo.Z + 1f);
        if (Ctx.BitJump != 0 && _now - n.StrandedStill > t.StrandedEscapeS + StrandedPickS && _now >= a.Combat.NextJumpAt)
        {
            a.Combat.JumpUntil = _now + 0.12;
            a.Combat.NextJumpAt = _now + 1.4;
        }
        a.Intent.Jump = _now < a.Combat.JumpUntil;
        return true;
    }

    /// <summary>[guess] How far round a shut-in spot a place with a way on is looked for: rings, metres, and the most it may be up or down.</summary>
    private static readonly float[] WayOnRings = [1f, 2f, 3f, 4.5f, 6f, 9f, 12f, 16f, 20f, 25f];
    private const float WayOnStepM = 2f;

    private FlowField? WayToSite(Agent a) => (uint)a.Objectives.Site < (uint)_sites.Length ? Nav.SiteFlow(a.Objectives.Site, a.Team) : a.Nav.Flow;

    /// <summary>The nearest floor about here that has a way to the objective it plays, another bearing each time it is asked in case the last was blocked.</summary>
    private bool NearestWayOn(Agent a, Vector3 feet, out Vector3 to)
    {
        to = default;
        if (WayToSite(a) is not { } field)
            return false;
        int turn = a.Nav.StrandedTries++;
        foreach (float ring in WayOnRings)
        {
            if (ring > _tuning.Navigation.StrandedReachM)
                break;
            float best = float.PositiveInfinity;
            for (int k = 0; k < 16; k++)
            {
                float bearing = (k + turn * 5) * MathF.Tau / 16f;
                Vector3 at = new(feet.X + MathF.Cos(bearing) * ring, feet.Y + MathF.Sin(bearing) * ring, feet.Z);
                if (!Nav.MapSnapToFloor(at, out Vector3 floor) || MathF.Abs(floor.Z - feet.Z) > WayOnStepM || Vector2.DistanceSquared(Flat(floor), Flat(at)) > 1f)
                    continue;
                // First only where it can walk straight to on the bare map (what is shut is what has cut it off), then anywhere.
                if (turn == 0 && !_map.ClearPath(feet, floor))
                    continue;
                // The first few tries the shortest way on; then whichever bearing comes first.
                float walk = field.DistanceFrom(floor);
                if (walk < best)
                {
                    (best, to) = (walk, floor);
                    if (turn >= 2)
                        return true;
                }
            }
            if (float.IsFinite(best))
                return true;
        }
        return turn == 0 && NearestWayOn(a, feet, out to);
    }

    /// <summary>Forgets every way it was going by: the next is looked for from where it stands.</summary>
    private void DropWay(Agent a)
    {
        a.Nav.Path.Clear();
        a.Nav.HasSteer = false;
        Nav.DropOwnWay(a, 1f);
    }
}
