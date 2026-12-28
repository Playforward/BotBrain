using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

/// <summary>
/// Whether somebody is getting anywhere (2026-12-27: bots walked to and fro on one spot, or round in circles, about once a
/// minute each). Two thirds of it came from changing its mind: a new goal, or its own way there once it was worked out, lay
/// behind it. So what lies behind counts for less while it walks, most of all when it has only just turned back
/// (<see cref="Behind"/>), and a loop that happens all the same is noticed here and broken by the kind of game.
/// </summary>
internal sealed partial class NavigationSystem
{
    private const double LoopStepS = 0.5;
    /// <summary>A loop: over the last three seconds no further off than this, though it walked this much or turned this far one way.</summary>
    private const float LoopNetM = 2.5f, LoopWalkM = 5f, LoopTurnRad = 240f * MathF.PI / 180f;
    /// <summary>[guess] Walking, for having a way it is going, m/s; and what counts as back the way it came: more than 110 degrees off it.</summary>
    private const float WalkingMS = 1.5f, BackCos = -0.34f;
    /// <summary>[guess] Something this close is reached in a step or two, whichever way it lies, metres.</summary>
    private const float AtHandM = 4f;

    internal bool CirclingOn => _tuning.Navigation.StopCircling;

    /// <summary>Whether the last three seconds were a loop that got nowhere; <paramref name="busy"/>: it is fighting or keeping a post, and starts afresh. No allocation: every bot, twice a second.</summary>
    internal bool WentRound(Agent a, Vector2 position, float yaw, bool busy)
    {
        ref NavState n = ref a.Nav;
        if (busy)
        {
            n.LoopCount = 0;
            return false;
        }
        if (_now < n.LoopAt)
            return false;
        n.LoopAt = _now + LoopStepS;
        n.Loop[n.LoopNext] = (position, yaw);
        n.LoopNext = (n.LoopNext + 1) % LoopTrail.Steps;
        n.LoopCount = Math.Min(n.LoopCount + 1, LoopTrail.Steps);
        if (n.LoopCount < LoopTrail.Steps)
            return false;
        (Vector2 first, float facing) = n.Loop[n.LoopNext];
        Vector2 last = first;
        float walked = 0, turned = 0;
        for (int i = 1; i < LoopTrail.Steps; i++)
        {
            (Vector2 at, float then) = n.Loop[(n.LoopNext + i) % LoopTrail.Steps];
            walked += Vector2.Distance(at, last);
            turned += WrapAngle(then - facing);
            (last, facing) = (at, then);
        }
        // The last second against the one before it: turned back?
        Vector2 middle = n.Loop[(n.LoopNext + 4) % LoopTrail.Steps].At, before = n.Loop[(n.LoopNext + 2) % LoopTrail.Steps].At;
        Vector2 now = position - middle, then2 = middle - before;
        if (now.LengthSquared() > 1f && then2.LengthSquared() > 1f && Vector2.Dot(now, then2) < BackCos * now.Length() * then2.Length()
            && _now - n.TurnedBackAt > 1)
        {
            n.TurnedBackAt = _now;
            Stats.TurnedBack++;
        }
        if (Vector2.Distance(first, position) >= LoopNetM || walked < LoopWalkM && MathF.Abs(turned) < LoopTurnRad)
            return false;
        n.LoopCount = 0; // the next is counted from here
        return true;
    }

    /// <summary>
    /// Whether it walks on where it was going while its own way is worked out, half a second or so: setting off by the shared
    /// field first and turning round when its own came was the commonest way of all to walk to and fro.
    /// </summary>
    internal bool WaitsForOwnWay(Agent a, Vector2 position)
    {
        if (!(CirclingOn || _tuning.Navigation.KeepsItsWay) || a.Way.Job is null || a.Way.Points.Count > 0 || _tick > a.Way.JobTick + OwnWayTicks)
            return false;
        // Only somebody walking, toward a point still ahead of it: anybody else sets off by the shared field.
        Vector2 going = new(_entities[a.EntityIndex].Vx, _entities[a.EntityIndex].Vy), to = a.Nav.Steer - position;
        float far = to.Length();
        bool on = going.Length() > WalkingMS && far > 1.5f && Vector2.Dot(going, to) > 0.5f * going.Length() * far;
        Stats.OwnWayWaits += on ? 1 : 0;
        return on;
    }

    /// <summary>Whether a place lies behind somebody who is walking: back the way it came, and not at hand.</summary>
    internal bool IsBehind(Agent a, Vector2 position, Vector2 place)
    {
        Vector2 going = new(_entities[a.EntityIndex].Vx, _entities[a.EntityIndex].Vy), to = place - position;
        float speed = going.Length(), far = to.Length();
        return speed > WalkingMS && far > AtHandM && Vector2.Dot(going, to) < BackCos * speed * far;
    }

    /// <summary>Whether it is walking, and about that way.</summary>
    internal bool WalksToward(Agent a, Vector2 way)
    {
        Vector2 going = new(_entities[a.EntityIndex].Vx, _entities[a.EntityIndex].Vy);
        float speed = going.Length();
        return speed > WalkingMS && Vector2.Dot(going, way) > 0.3f * speed * way.Length();
    }

    /// <summary>Whether a shared field would take somebody who is walking back the way it came, whichever way its end lies.</summary>
    internal bool LeadsBack(Agent a, Vector2 position, FlowField field)
    {
        if (!_tuning.Navigation.KeepsItsWay)
            return false;
        Vector2 going = new(_entities[a.EntityIndex].Vx, _entities[a.EntityIndex].Vy);
        float speed = going.Length();
        if (speed < WalkingMS)
            return false;
        Vector2 to = field.SteerPoint(Feet(a)) - position;
        return Vector2.Dot(going, to) < BackCos * speed * to.Length();
    }

    /// <summary>
    /// Whether going to a place would turn somebody who is walking round: by the way there, not by where it lies, since the way to
    /// something ahead may lead back (2026-12-28: judged as the crow flies, a third of all turning back was missed). The way is
    /// that of the shared field to the roam point nearest the place.
    /// </summary>
    internal bool WayLeadsBack(Agent a, Vector2 position, Vector2 place)
    {
        Vector2 going = new(_entities[a.EntityIndex].Vx, _entities[a.EntityIndex].Vy);
        if (going.LengthSquared() < WalkingMS * WalkingMS)
            return false;
        float far = Vector2.Distance(position, place);
        MapPoint[] points = Ctx.RoamPoints;
        if (far < Scaled(25f) || points.Length == 0 || !EnsureRoamFields())
            return IsBehind(a, position, place);
        int nearest = -1;
        float best = 0.5f * far; // none by there: as the crow flies
        best *= best;
        for (int i = 0; i < points.Length; i++)
        {
            float d2 = Vector2.DistanceSquared(points[i].Position, place);
            if (d2 < best)
                (nearest, best) = (i, d2);
        }
        return nearest < 0 ? IsBehind(a, position, place) : LeadsBack(a, position, RoamFlow(a.Team)[nearest]);
    }

    /// <summary>What something new is still worth when it lies behind: turning back costs a walk twice, and doing it again at once looks lost.</summary>
    internal float Behind(Agent a, Vector2 position, Vector2 place)
    {
        NavigationTuning t = _tuning.Navigation;
        if (!t.StopCircling || !IsBehind(a, position, place))
            return 1f;
        return _now - a.Nav.TurnedBackAt < t.TurnBackAgainS || _now < a.Nav.SettledUntil ? t.TurnBackAgainWorth : t.TurnBackWorth;
    }
}
