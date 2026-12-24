using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Reasons to drive that are not an objective (2026-12-23), for a match with none and for a boat, whose road does not reach
/// one. An armed driver goes after the enemy its side has news of; an unarmed one carries itself, and whoever climbs in, to
/// near the fight; with no news either of them goes somewhere worth a look. In a game nobody gets out in, one errand follows
/// the next. All of it off with <c>driving.own_reasons</c>.
/// </summary>
internal sealed partial class VehicleRacingModule
{
    private bool OwnReasons(VehicleState v) => _course is not null || (Flies(v) ? FlyT.Enabled : DriveT.OwnReasons);

    /// <summary>A vehicle whose driver never means to stop: there is nothing to get out into, or it has a gun under its thumb and no objective to be at.</summary>
    private bool Roves(VehicleState v) => DriveT.OwnReasons && _course is null && (!FootMode || (ArmedAtWheel(v) && _sites.Length == 0));

    /// <summary>Nearly there: where next is thought of on the move, not at a standstill. True when that was just done.</summary>
    private bool OnToTheNext(Agent a, VehicleState v)
    {
        if (!Roves(v) || a.Vehicle.DriveJob is not null || !a.Vehicle.HasDrivePark || a.Vehicle.DriveNeedsReroute || a.Vehicle.DriveNoPlan
            || Vector2.Distance(Flat(VehicleAt(v)), Flat(a.Vehicle.DrivePark)) > MathF.Max(3f * Ctx.DriveOf(v.Class).LengthM, 3f * Ctx.VehicleSpeed(v)))
            return false;
        return Ctx.PathBudget > 1 && RequestErrand(a, v);
    }

    /// <summary>Whether this driver goes on to something else rather than get out: nothing to get out into, or a gun under its thumb.</summary>
    private bool NextErrand(Agent a, VehicleState v)
    {
        if (!Roves(v))
            return false;
        a.Vehicle.DrivePhase = DrivePhase.None;
        a.Vehicle.HasDrivePark = a.Vehicle.DriveNoPlan = false;
        a.Vehicle.DriveStucks = 0;
        a.Vehicle.SeatedAt = _now;
        return true;
    }

    /// <summary>Where the enemy was last known to be: the freshest and nearest news a side has.</summary>
    internal Vector3? News(byte team, Vector2 from)
    {
        Vector3? best = null;
        float least = float.MaxValue;
        foreach (Contact c in Ctx.Contacts)
        {
            float age = (float)(_now - c.At);
            float worth = Vector2.Distance(c.Position, from) * (1f + age / DriveT.NewsS);
            if (c.Team == team && age < DriveT.NewsS && worth < least)
                (best, least) = (new Vector3(c.Position, float.IsNaN(c.Z) ? _map.GroundAt(c.Position) : c.Z), worth);
        }
        return best;
    }

    /// <summary>Somewhere worth a look, not just round the corner.</summary>
    internal Vector3? SomewhereElse(Agent a, Vector2 from)
    {
        if (_roamPoints.Length == 0)
            return null;
        Vector3 best = default;
        float most = -1;
        for (int k = 0; k < 4; k++)
        {
            Vector3 at = _map.PointAt(_roamPoints[a.SimRng.NextInt(_roamPoints.Length)]);
            float far = Vector2.Distance(Flat(at), from) * a.SimRng.Range(0.5f, 1f);
            if (far > most)
                (best, most) = (at, far);
        }
        return best;
    }

    private bool RequestErrand(Agent a, VehicleState v)
    {
        if (!DriveT.OwnReasons)
            return false;
        CancellationToken ct;
        try
        {
            ct = Ctx.Cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        Vector2 from = Flat(VehicleAt(v));
        int site = NearestBusiness(a.Team, from);
        bool hunts = false;
        Vector3? to = site >= 0 ? new Vector3(_sites[site].Stand, _sites[site].StandZ) : null;
        // News of the place it is already at has been looked into.
        if (to is null && News(a.Team, from) is { } news && Vector2.Distance(Flat(news), from) > PassWithinLengths * Ctx.DriveOf(v.Class).LengthM)
            (to, hunts) = (news, true);
        to ??= SomewhereElse(a, from);
        if (Floats(v) && to is { } ashore)
            to = _map.Nav?.NearestWater(ashore, Ctx.DriveOf(v.Class).WidthM / 2, DriveT.ShoreReachM);
        if (to is not { } goal)
            return false;
        AskRoute(a, v, goal, site, hunts && !ArmedAtWheel(v) ? DriveT.ShortOfM : 0, ct);
        Stats.ErrandDrives++;
        Stats.ErrandHunts += hunts ? 1 : 0;
        return true;
    }

    /// <summary>[guess] Nearer than this many of its own lengths, an armed driver goes by its target rather than at it.</summary>
    private const float PassWithinLengths = 4f;

    internal int NearestBusiness(byte team, Vector2 from)
    {
        int best = -1;
        for (int i = 0; i < _sites.Length; i++)
            if (_sites[i].Carry == 0 && Business(i, team) > 0 && (best < 0 || Vector2.DistanceSquared(_sites[i].Stand, from) < Vector2.DistanceSquared(_sites[best].Stand, from)))
                best = i;
        return best;
    }

    /// <summary>An armed driver under way turns to whoever it sees: the route is asked for again as they move off. True when that was just done.</summary>
    private bool ChaseNews(Agent a, VehicleState v)
    {
        if (!DriveT.OwnReasons || _sites.Length > 0 || !ArmedAtWheel(v) || a.Vehicle.DriveJob is not null || !a.Vehicle.HasDrivePark
            || a.Vehicle.Gun is not { Target: not 0 } gun || _now < gun.NextChaseAt)
            return false;
        gun.NextChaseAt = _now + a.SimRng.Range(1.2f, 2.5f);
        Vector3 at = VehicleAt(v), to = gun.At;
        float away = Vector2.Distance(Flat(to), Flat(at)), length = Ctx.DriveOf(v.Class).LengthM;
        if (away < PassWithinLengths * length)
        {
            // On top of it: past it and round for another go, not nose to nose.
            Vector2 on = away > 1f ? (Flat(to) - Flat(at)) / away : new Vector2(1, 0);
            Vector2 side = new Vector2(-on.Y, on.X) * (a.SimRng.NextFloat() < 0.5f ? -1 : 1);
            Vector2 beyond = Flat(to) + (on * a.SimRng.Range(4f, 8f) + side * a.SimRng.Range(2f, 5f)) * length;
            to = new Vector3(beyond, to.Z);
            if (_map.Nav is { } nav)
            {
                if (!nav.Snap(to, length, out Vector3 floor))
                    return false; // no room beyond: on as it is
                to = floor;
            }
            gun.NextChaseAt = _now + 3;
        }
        else if (Vector2.Distance(Flat(to), Flat(a.Vehicle.DrivePark)) < 0.3f * away + 4f)
            return false; // it is heading there already
        a.Vehicle.DrivePark = Floats(v) && _map.Nav?.NearestWater(to, Ctx.DriveOf(v.Class).WidthM / 2, DriveT.ShoreReachM) is { } afloat ? afloat : to;
        gun.Chasing = true;
        RequestReroute(a, at, Ctx.DriveOf(v.Class), urgent: true);
        return true;
    }
}
